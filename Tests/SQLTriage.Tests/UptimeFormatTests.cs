/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Guards <see cref="UptimeFormat"/>, the one formatter for process uptime and GC collection rates (Perf
    /// Inspector tiles, the Managed heap card and the memory dump text). Born 2026-10-12: an uptime printed as
    /// <c>0.14:24:42</c> was read as 14 minutes, and a normal 2.3 gen-2 collections per minute became a P1.
    /// </summary>
    public sealed class UptimeFormatTests
    {
        [Theory]
        [InlineData(0, "0 s", "under 1 m")]
        [InlineData(59, "59 s", "under 1 m")]
        [InlineData(14 * 3600 + 24 * 60 + 42, "14 h 24 m 42 s", "14 h 24 m")]
        [InlineData(26 * 3600, "1 d 02 h 00 m 00 s", "1 d 02 h 00 m")]
        [InlineData(30 * 86400, "30 d 00 h 00 m 00 s", "30 d 00 h 00 m")]
        [InlineData(5 * 60 + 3, "5 m 03 s", "5 m")]
        public void Uptime_is_written_with_unit_words_never_a_dotted_day_field(int seconds, string withSeconds, string withoutSeconds)
        {
            Assert.Equal(withSeconds, UptimeFormat.Format(TimeSpan.FromSeconds(seconds)));
            Assert.Equal(withoutSeconds, UptimeFormat.Format(TimeSpan.FromSeconds(seconds), includeSeconds: false));
            Assert.Equal(withSeconds, UptimeFormat.Format((double)seconds));
        }

        [Fact]
        public void A_negative_or_NaN_uptime_shows_as_zero()
        {
            Assert.Equal("0 s", UptimeFormat.Format(TimeSpan.FromSeconds(-5)));
            Assert.Equal("0 s", UptimeFormat.Format(double.NaN));
            Assert.Equal("0 s", UptimeFormat.Format(-1.0));
        }

        [Fact]
        public void The_rate_is_the_lifetime_average_per_minute()
        {
            // The 2026-10-12 screenshot: 2,003 gen-2 collections over 0.14:24:42 = 51,882 s.
            Assert.Equal(2.316, UptimeFormat.PerMinute(2003, 51882), 3);
            Assert.Equal(10.0, UptimeFormat.PerMinute(10, 60));
            Assert.Equal("41.0 / 2.0 / 2.3 per min", UptimeFormat.RatesText(35451, 1729, 2003, 51882));
        }

        [Fact]
        public void A_zero_uptime_never_divides_by_zero()
        {
            Assert.Equal(0.0, UptimeFormat.PerMinute(2003, 0));
            Assert.Equal(0.0, UptimeFormat.PerMinute(2003, -3));
            Assert.Equal(0.0, UptimeFormat.PerMinute(2003, double.NaN));
            Assert.Equal("n/a", UptimeFormat.RatesText(1, 2, 3, 0));
        }

        /// <summary>
        /// A TRIPWIRE, NOT THE GUARANTEE: it scans source CHARACTERS for a <c>d\.hh</c> TimeSpan pattern (verbatim or
        /// escaped) in any .cs or .razor file outside Tests/ and the formatter itself. A pattern assembled at run time,
        /// or a different misleading pattern, passes it. The guarantee is that the three sites call
        /// <see cref="UptimeFormat"/>; this only catches the exact shape that caused the 2026-10-12 P1.
        /// </summary>
        [Fact]
        public void Tripwire_no_source_formats_a_TimeSpan_with_a_dotted_day_field()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var skip = new[] { "bin", "obj", "Tests", ".git", "node_modules", ".vs" };
            var pattern = new Regex(@"d\\{1,2}\.hh", RegexOptions.CultureInvariant);
            var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(seg => skip.Contains(seg, StringComparer.OrdinalIgnoreCase)))
                .Where(f => !string.Equals(Path.GetFileName(f), "UptimeFormat.cs", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.True(files.Count > 100, $"the scan found only {files.Count} source files under {root}; it would pass over nothing");
            var offenders = files
                .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, i, line)))
                .Where(x => pattern.IsMatch(x.line))
                .Select(x => $"{Path.GetRelativePath(root, x.f)}:{x.i + 1}: {x.line.Trim()}")
                .ToList();
            Assert.True(offenders.Count == 0,
                "Uptime must go through UptimeFormat.Format (a 'd\\.hh' pattern reads 14 hours as 14 minutes):\n" + string.Join("\n", offenders));
        }
    }
}
