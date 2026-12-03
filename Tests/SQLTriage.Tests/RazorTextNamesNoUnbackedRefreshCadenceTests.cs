/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT: no shipped page or component TEXT a user sees names a fixed refresh period the page does
    /// not run. Lane small-noctext (2026-11-03): Pages/AlertsNoc.razor said "Refreshes every 30 s" while the
    /// page itself runs no timer. It redraws when the alert engine raises OnAlertsChanged (every completed
    /// cycle, on AlertEvaluation:BaseTickSeconds, default 30) and when Refresh is pressed, so the period was
    /// false whenever the engine was stopped, a tick overran, a cycle returned early or the tick was configured.
    /// It now says "Updates when an alert changes, or press Refresh". Twin of
    /// DashboardTextNamesNoRefreshCadenceTests, which covers the shipped dashboard JSON.
    ///
    /// <para><b>A TRIPWIRE ON CHARACTERS, NOT A GUARANTEE.</b> It reads the SOURCE text of every .razor and
    /// .razor.cs file outside Tests, bin and obj, with comments removed by
    /// CollectorDeployUnreachableTests.StripComments (Razor, HTML, C# block, and C# line comments that start
    /// a line), and flags a line that pairs a cadence verb (refresh, reload, re-read, re-run, update, poll, tick,
    /// advance, persist, check, redraw, sync) with a period ("every N s|sec|seconds|min|minutes|h|hours", or
    /// "N-second|minute|hour"). It reads source, not the build, so it sees every page on both axes, including
    /// AlertsNoc, which the community build drops (buildprofile.targets, operations module, SQLTExcludeOperations). Blind spots, by design: a period
    /// in words ("every five seconds"), a verb it does not list, a sentence split across lines, text built in
    /// other .cs files or read from resources or JSON, and a "//" comment that does not start its line (it is
    /// read as text). A line naming a period with no cadence verb ("Log backup every 15 min", a job schedule
    /// label in Remediation.razor) is not a page cadence and is not flagged.</para>
    ///
    /// <para><b>Backed text is allowed by a row that names its backing constant</b> (<see cref="Backed"/>),
    /// and Backed_cadence_text_matches_its_constant reads that constant, so the text and the timer cannot
    /// drift apart in silence. A row that stops matching any line fails the census too.</para>
    ///
    /// <para><b>The welcome tour's narration</b> (MarqueeRoutes.Default, a .cs file the page scan cannot see) is
    /// read as data, not as characters: Tour_narration_names_no_unbacked_period walks the real stop list, and any
    /// narration naming a period at all (no cadence verb needed, since the tour speaks in prose) must match a
    /// <see cref="BackedTour"/> row whose period is read from the code. Added in fix round 1 (gate N-TWIN-1): the
    /// Code Hotspots stop said "snapshots every 5 minutes" while CodeHotspots:CaptureIntervalMinutes can change it.</para>
    /// </summary>
    public class RazorTextNamesNoUnbackedRefreshCadenceTests
    {
        private const string CadenceVerb =
            @"\b(?:auto-?)?(?:refresh|reload|re-read|re-run|updat|poll|tick|advanc|persist|check|redraw|sync)\w*";

        private const string CadencePeriod =
            @"(?:\bevery\s+\d+(?:[.,]\d+)?\s*(?:ms|s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?)\b|\b\d+-(?:second|minute|hour)\b)";

        /// <summary>A cadence verb and a period within 60 characters on one line, in either order.</summary>
        internal static readonly Regex Cadence = new(
            CadenceVerb + @"[^\n]{0,60}?" + CadencePeriod + "|" + CadencePeriod + @"[^\n]{0,60}?" + CadenceVerb,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex StatedEvery = new(
            @"\bevery\s+(?<n>\d+(?:\.\d+)?)\s*(?<u>ms|s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Folders that are not shipped page source. Matched on the repo-relative path.</summary>
        private static readonly Regex NotPageSource = new(
            @"\\(bin|obj|publish|release|Tests|PerformanceMonitor-main|node_modules|\.git|\.ignore)\\",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>One allowed line: the file, a phrase the line contains, what backs it, and the period the
        /// backing code really runs, read from the code.</summary>
        internal sealed record BackedCadence(string File, string Phrase, string Backing, Func<TimeSpan> Period);

        internal static readonly BackedCadence[] Backed =
        {
            new("Pages/Settings.razor", "Auto-advances every 8 s",
                "WelcomeTourService.Start(int holdMs = 8000): Task.Delay(_holdMs) in AdvanceAfterDelayAsync; both callers "
                + "(Settings.razor.cs, MainLayout.razor) call Tour.Start() with no argument",
                () => TimeSpan.FromMilliseconds(TourStartDefaultHoldMs())),
            new("Pages/Settings.razor", "Session heartbeats are persisted every 5 minutes",
                "UptimeTrackerService.DefaultHeartbeatMinutes = 5: the heartbeat Timer's period",
                () => TimeSpan.FromMinutes(UptimeHeartbeatMinutes())),
        };

        /// <summary>A period named anywhere in a tour narration, with or without a cadence verb.</summary>
        private static readonly Regex AnyPeriod = new(CadencePeriod, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>One allowed tour narration: the stop's route, a phrase its narration contains, what backs it,
        /// and the period the backing code really runs when nothing is configured.</summary>
        internal sealed record BackedNarration(string Route, string Phrase, string Backing, Func<TimeSpan> Period);

        internal static readonly BackedNarration[] BackedTour =
        {
            new("/code-hotspots", "snapshots every 12 hours by default",
                "CodeHotspotsCacheService: CodeHotspots:CaptureIntervalMinutes, default 720 (DefaultCaptureIntervalMinutes), read back as LiveTickInterval "
                + "from a service built with no configuration",
                HotspotsDefaultCaptureInterval),
        };

        private static TimeSpan HotspotsDefaultCaptureInterval()
        {
            var path = Path.Combine(Path.GetTempPath(), $"hotspots-tour-backing-{Guid.NewGuid():N}.db");
            try
            {
                using var svc = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, path);
                return svc.LiveTickInterval;
            }
            finally
            {
                // SQLite WAL files cling for a moment after dispose; ignore if locked (as CodeHotspotsCacheServiceTests does).
                foreach (var p in new[] { path, path + "-wal", path + "-shm" })
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }
        }

        private static int TourStartDefaultHoldMs()
        {
            var start = typeof(WelcomeTourService).GetMethod(nameof(WelcomeTourService.Start))
                ?? throw new InvalidOperationException("WelcomeTourService.Start is gone, so the backing row cannot be read.");
            var hold = start.GetParameters().SingleOrDefault(p => p.Name == "holdMs")
                ?? throw new InvalidOperationException("WelcomeTourService.Start has no holdMs parameter, so the backing row cannot be read.");
            return Convert.ToInt32(hold.DefaultValue, CultureInfo.InvariantCulture);
        }

        private static int UptimeHeartbeatMinutes()
        {
            var field = typeof(UptimeTrackerService).GetField("DefaultHeartbeatMinutes", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException("UptimeTrackerService.DefaultHeartbeatMinutes is gone, so the backing row cannot be read.");
            return Convert.ToInt32(field.GetRawConstantValue(), CultureInfo.InvariantCulture);
        }

        /// <summary>The trimmed lines of one source text that name a cadence, comments removed first.</summary>
        internal static List<string> CadenceLines(string source) =>
            CollectorDeployUnreachableTests.StripComments(source)
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => Cadence.IsMatch(l))
                .ToList();

        /// <summary>Every .razor and .razor.cs file outside Tests, bin and obj, repo-relative with forward slashes.</summary>
        private static List<(string Rel, string Full)> PageSourceFiles()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase))
                .Select(f => (Rel: f.Substring(root.Length).TrimStart('\\', '/'), Full: f))
                .Where(f => !NotPageSource.IsMatch("\\" + f.Rel))
                .Select(f => (Rel: f.Rel.Replace('\\', '/'), f.Full))
                .OrderBy(f => f.Rel, StringComparer.Ordinal)
                .ToList();
        }

        private static TimeSpan StatedPeriod(string phrase)
        {
            var m = StatedEvery.Match(phrase);
            Assert.True(m.Success, $"the backed phrase \"{phrase}\" states no 'every N <unit>' period this test can read.");
            var n = double.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            return m.Groups["u"].Value.ToLowerInvariant() switch
            {
                "ms" => TimeSpan.FromMilliseconds(n),
                "s" or "sec" or "secs" or "second" or "seconds" => TimeSpan.FromSeconds(n),
                "m" or "min" or "mins" or "minute" or "minutes" => TimeSpan.FromMinutes(n),
                _ => TimeSpan.FromHours(n),
            };
        }

        // ── The shipped text ─────────────────────────────────────────────────────────────────

        [Fact]
        public void Shipped_razor_text_names_no_unbacked_refresh_cadence()
        {
            var files = PageSourceFiles();
            var offenders = new List<string>();
            var seen = new HashSet<BackedCadence>();

            foreach (var (rel, full) in files)
            {
                foreach (var line in CadenceLines(File.ReadAllText(full)))
                {
                    var row = Backed.FirstOrDefault(b => b.File == rel && line.Contains(b.Phrase, StringComparison.Ordinal));
                    if (row is null) offenders.Add(rel + ": " + line);
                    else seen.Add(row);
                }
            }

            Assert.True(offenders.Count == 0,
                "Page text names a refresh period. Say what really triggers the update (\"Updates when an alert changes, "
                + "or press Refresh\"), or, if a timer in the code runs exactly that period, add a Backed row naming the "
                + $"constant. Scanned {files.Count} files:{Environment.NewLine}" + string.Join(Environment.NewLine, offenders));

            var stale = Backed.Where(b => !seen.Contains(b)).Select(b => b.File + ": \"" + b.Phrase + "\"").ToList();
            Assert.True(stale.Count == 0,
                "A Backed row matches no cadence line any more; delete the row or fix its phrase:" + Environment.NewLine
                + string.Join(Environment.NewLine, stale));
        }

        /// <summary>The haystack before the needle: the scan must reach the pages it guards, including
        /// AlertsNoc, which only the full build compiles. A scan that read nothing would pass over everything.</summary>
        [Fact]
        public void The_scan_reads_every_page_including_the_operations_only_ones()
        {
            var rels = PageSourceFiles().Select(f => f.Rel).ToHashSet(StringComparer.Ordinal);

            Assert.Contains("Pages/AlertsNoc.razor", rels);
            Assert.Contains("Pages/Settings.razor", rels);
            Assert.Contains("Pages/Settings.razor.cs", rels);
            Assert.Contains("Components/Layout/MainLayout.razor", rels);
            Assert.True(rels.Count(r => r.EndsWith(".razor", StringComparison.Ordinal)) >= 100,
                $"only {rels.Count} page source files were found; the walk has stopped reaching the page tree.");
        }

        [Fact]
        public void The_noc_page_says_it_updates_on_change()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "AlertsNoc.razor");
            var text = CollectorDeployUnreachableTests.StripComments(File.ReadAllText(path));

            Assert.Contains("Updates when an alert changes, or press Refresh", text, StringComparison.Ordinal);
            Assert.Empty(CadenceLines(text));
        }

        /// <summary>N3: each allowed line states the period its backing code really runs.</summary>
        [Fact]
        public void Backed_cadence_text_matches_its_constant()
        {
            foreach (var row in Backed)
            {
                Assert.True(StatedPeriod(row.Phrase) == row.Period(),
                    $"{row.File} says \"{row.Phrase}\" but its backing code runs every {row.Period()} ({row.Backing}). "
                    + "Change the text or the constant, never one alone.");
            }
        }

        /// <summary>N-TWIN-1: the tour narration is user text too (WelcomeTourOverlay renders CurrentStop.Narration),
        /// but it lives in a .cs list the page scan cannot see. Walk the real stops; a narration naming any period
        /// needs a BackedTour row, and the row's stated period must equal what its backing code runs.</summary>
        [Fact]
        public void Tour_narration_names_no_unbacked_period()
        {
            Assert.NotEmpty(MarqueeRoutes.Default);
            var offenders = new List<string>();
            var seen = new HashSet<BackedNarration>();

            foreach (var stop in MarqueeRoutes.Default)
            {
                if (!AnyPeriod.IsMatch(stop.Narration)) continue;
                var row = BackedTour.FirstOrDefault(b => b.Route == stop.Route && stop.Narration.Contains(b.Phrase, StringComparison.Ordinal));
                if (row is null) offenders.Add(stop.Route + ": " + stop.Narration);
                else seen.Add(row);
            }

            Assert.True(offenders.Count == 0,
                "A welcome-tour narration names a period that no BackedTour row backs. Say \"by default\" where the period "
                + "is configurable and add a row that reads the default from the code, or drop the period:"
                + Environment.NewLine + string.Join(Environment.NewLine, offenders));

            var stale = BackedTour.Where(b => !seen.Contains(b)).Select(b => b.Route + ": \"" + b.Phrase + "\"").ToList();
            Assert.True(stale.Count == 0,
                "A BackedTour row matches no narration any more; delete the row or fix its phrase:" + Environment.NewLine
                + string.Join(Environment.NewLine, stale));

            foreach (var row in BackedTour)
            {
                Assert.True(StatedPeriod(row.Phrase) == row.Period(),
                    $"the {row.Route} tour stop says \"{row.Phrase}\" but its backing code runs every {row.Period()} "
                    + $"({row.Backing}). Change the text or the default, never one alone.");
            }
        }

        /// <summary>The tour's text is backed by Start's DEFAULT hold, which is only true while every caller
        /// passes no hold of its own. A character tripwire over the same page source files.</summary>
        [Fact]
        public void The_tour_is_started_with_its_default_hold()
        {
            var calls = PageSourceFiles()
                .SelectMany(f => Regex.Matches(CollectorDeployUnreachableTests.StripComments(File.ReadAllText(f.Full)),
                        @"\bTour\.Start\((?<args>[^)]*)\)")
                    .Select(m => (File: f.Rel, Args: m.Groups["args"].Value.Trim())))
                .ToList();

            Assert.NotEmpty(calls);
            var withArgs = calls.Where(c => c.Args.Length > 0).Select(c => $"{c.File}: Tour.Start({c.Args})").ToList();
            Assert.True(withArgs.Count == 0,
                "A caller passes its own hold, so \"Auto-advances every 8 s\" in Settings.razor no longer follows "
                + "WelcomeTourService.Start's default:" + Environment.NewLine + string.Join(Environment.NewLine, withArgs));
        }

        // ── The matcher, on planted text ─────────────────────────────────────────────────────

        [Theory]
        [InlineData("<div>\n    Refreshes every 30 s &nbsp;·&nbsp;\n</div>")]
        [InlineData("<small>Polls every 15 s</small>")]
        [InlineData("<p>This view updates every 2 minutes.</p>")]
        [InlineData("<span title=\"Reloads every 10 sec\">x</span>")]
        [InlineData("<p>A 30-second refresh keeps it current.</p>")]
        public void The_matcher_flags_planted_cadence_text(string source)
        {
            Assert.Single(CadenceLines(source));
        }

        [Theory]
        [InlineData("@* refreshes every 10 s *@\n<div>ok</div>")]
        [InlineData("<!-- refreshes every 10 s -->\n<div>ok</div>")]
        [InlineData("@code {\n    // refreshes every 10 s\n    /* polls every 5 s */\n}")]
        [InlineData("<button style=\"padding: 5px 12px; font-size: 12px;\" @onclick=\"Refresh\">Refresh</button>")]
        [InlineData("<option value=\"30\" selected=\"@(RefreshIntervalSeconds == 30)\">30 sec</option>")]
        [InlineData("<div>Updates when an alert changes, or press Refresh &nbsp;·&nbsp;</div>")]
        [InlineData("ScheduleLane.LogBackupEvery15Min => \"Log backup every 15 min\",")]
        [InlineData("<p>The time limit for each check. It is never less than 30 seconds.</p>")]
        public void The_matcher_ignores_comments_css_option_labels_and_non_cadence_periods(string source)
        {
            Assert.Empty(CadenceLines(source));
        }
    }
}
