/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Globalization;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The ONE formatter for process uptime, job and run durations, and GC collection rates.
    ///
    /// <para><b>INVARIANT:</b> every display of process uptime goes through <see cref="Format(TimeSpan, bool)"/>,
    /// and every GC collection count shown to the user carries a per-minute rate from <see cref="PerMinute"/> or
    /// <see cref="RatesText"/>, computed with the uptime of the SAME snapshot the counts came from. Tested by
    /// <c>UptimeFormatTests</c> and <c>DurationFormatCensusTests</c> (the formatter, the rate, an IL census of TimeSpan formatting, and a character tripwire that no other source file
    /// formats a TimeSpan with a <c>d\.hh</c> pattern).</para>
    ///
    /// <para>Born 2026-10-12 (lane app-memory-700mb-gen2-storm). The Perf Inspector printed uptime as
    /// <c>d\.hh\:mm\:ss</c>, so <c>0.14:24:42</c> (14 hours 24 minutes) was read as 14 minutes, and 2,003 gen-2
    /// collections at 2.3 per minute were reported as a "gen-2 storm". The words "d", "h", "m" and "s" cannot be
    /// misread that way.</para>
    /// </summary>
    public static class UptimeFormat
    {
        /// <summary>
        /// <c>59 s</c>, <c>5 m 03 s</c>, <c>14 h 24 m 42 s</c>, <c>1 d 02 h 05 m 07 s</c>. Without seconds:
        /// <c>under 1 m</c>, <c>5 m</c>, <c>14 h 24 m</c>, <c>1 d 02 h 05 m</c>. A negative span shows as zero.
        /// </summary>
        public static string Format(TimeSpan uptime, bool includeSeconds = true)
        {
            if (uptime < TimeSpan.Zero) uptime = TimeSpan.Zero;
            var d = (int)uptime.TotalDays;
            int h = uptime.Hours, m = uptime.Minutes, s = uptime.Seconds;
            var ic = CultureInfo.InvariantCulture;
            string head;
            if (d > 0) head = string.Format(ic, "{0} d {1:00} h {2:00} m", d, h, m);
            else if (h > 0) head = string.Format(ic, "{0} h {1:00} m", h, m);
            else if (m > 0) head = string.Format(ic, "{0} m", m);
            else return includeSeconds ? string.Format(ic, "{0} s", s) : "under 1 m";
            return includeSeconds ? string.Format(ic, "{0} {1:00} s", head, s) : head;
        }

        /// <summary>Same as <see cref="Format(TimeSpan, bool)"/>, from seconds. NaN and negatives show as zero.</summary>
        public static string Format(double uptimeSeconds, bool includeSeconds = true)
            => Format(double.IsNaN(uptimeSeconds) || uptimeSeconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(uptimeSeconds), includeSeconds);

        /// <summary>
        /// Lifetime average: <paramref name="count"/> divided by the uptime in minutes. Returns 0 when the uptime is
        /// zero, negative or NaN, so a snapshot taken in the first instant never divides by zero.
        /// </summary>
        public static double PerMinute(long count, double uptimeSeconds)
        {
            if (double.IsNaN(uptimeSeconds) || uptimeSeconds <= 0) return 0;
            return count / (uptimeSeconds / 60.0);
        }

        /// <summary>
        /// The three generation rates as one line, e.g. <c>41.2 / 1.9 / 2.3 per min</c>; <c>n/a</c> when the uptime
        /// is not yet known (zero), because a rate over no time is not a number anyone should read.
        /// </summary>
        public static string RatesText(long gen0, long gen1, long gen2, double uptimeSeconds)
        {
            if (double.IsNaN(uptimeSeconds) || uptimeSeconds <= 0) return "n/a";
            var ic = CultureInfo.InvariantCulture;
            return string.Format(ic, "{0:0.0} / {1:0.0} / {2:0.0} per min",
                PerMinute(gen0, uptimeSeconds), PerMinute(gen1, uptimeSeconds), PerMinute(gen2, uptimeSeconds));
        }
    }
}
