/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Globalization;
using System.Reflection;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane small-followups-0924, item 1 (SMALL-D1 = A): a time taken from a UTC clock and shown to a
    /// person says it is UTC. Pins <see cref="TimeText.Utc"/> for each DateTimeKind, and Check Trend's
    /// parse of the stored UTC string. The callers are not censused (see the comment on TimeText).
    /// </summary>
    public class TimeTextTests
    {
        private static readonly DateTime UtcInstant = new(2026, 9, 24, 11, 24, 9, DateTimeKind.Utc);

        [Fact]
        public void A_Utc_value_is_formatted_as_it_is_and_labelled()
        {
            Assert.Equal("11:24:09 UTC", TimeText.Utc(UtcInstant, "HH:mm:ss"));
            Assert.Equal("2026-09-24 11:24 UTC", TimeText.Utc(UtcInstant, "yyyy-MM-dd HH:mm"));
        }

        [Fact]
        public void A_Local_value_is_converted_to_UTC_before_it_is_formatted()
        {
            var local = UtcInstant.ToLocalTime();
            Assert.Equal(DateTimeKind.Local, local.Kind);
            Assert.Equal("11:24:09 UTC", TimeText.Utc(local, "HH:mm:ss"));
        }

        [Fact]
        public void An_Unspecified_value_is_taken_as_UTC_and_not_shifted()
        {
            var unspecified = new DateTime(2026, 9, 24, 11, 24, 9, DateTimeKind.Unspecified);
            Assert.Equal("11:24:09 UTC", TimeText.Utc(unspecified, "HH:mm:ss"));
        }

        [Fact]
        public void The_text_uses_the_invariant_calendar_whatever_the_thread_culture()
        {
            var before = CultureInfo.CurrentCulture;
            try
            {
                // th-TH formats with the Buddhist calendar (year 2569), so a culture-bound format shows.
                CultureInfo.CurrentCulture = new CultureInfo("th-TH");
                Assert.Equal("2026-09-24 UTC", TimeText.Utc(UtcInstant, "yyyy-MM-dd"));
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        }

        [Fact]
        public void Check_Trend_parses_a_stored_recorded_at_as_UTC_without_shifting_it()
        {
            var parse = typeof(SQLTriage.Pages.CheckTrend).GetMethod("ParseDate", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(parse);

            // SQLite datetime('now') writes this shape: UTC, no zone.
            var parsed = (DateTime)parse!.Invoke(null, new object?[] { "2026-09-24 23:30:05" })!;
            Assert.Equal(DateTimeKind.Utc, parsed.Kind);
            Assert.Equal(new DateTime(2026, 9, 24, 23, 30, 5, DateTimeKind.Utc), parsed);
            Assert.Equal("2026-09-24 23:30 UTC", TimeText.Utc(parsed, "yyyy-MM-dd HH:mm"));

            var bad = (DateTime)parse.Invoke(null, new object?[] { "not a date" })!;
            Assert.Equal(DateTime.MinValue, bad);
        }
    }
}
