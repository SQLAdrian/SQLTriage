/* In the name of God, the Merciful, the Compassionate */
/*
 * BuildCatalogueService: judges a detected SQL Server build against ONE reference, Config/sql-build-catalogue.json
 * from the active bundle (refreshed from Microsoft's published builds workbook and lifecycle pages by
 * scripts/update-build-catalogue.py, which records each source and its retrieval time; re-verified by
 * `python scripts/update-build-catalogue.py --verify`; see docs/BUILD-REFERENCE.md).
 *
 * INVARIANT (lane patch-currency, 2026-11-10): every surface that reports a SQL Server patch level or support status
 * gets its sentence from ONE function, Describe (and the helpers this type owns: the nested Wording class), reading this
 * one catalogue. No surface says "current" when it cannot know: a stale (over 30 days) or undated reference, a catalogue
 * that could not be loaded or read, a build newer than the reference, a build not in it or older than all of it
 * (pre-release), a version or engine edition that could not be read, and a cloud-managed engine each say so in plain
 * words. Vendored third-party scripts (sp_Blitz) are excepted by name.
 * Census, by its real name: SQLTriage.Tests.BuildStatusReadCensusTests (IL over the built product: every member that
 * calls a getter of BuildStatus, MissedUpdate or MissedFix is this type or carries [ReadsBuildStatus("why")]), with its
 * phrase TRIPWIRE Tripwire_no_product_string_says_cus_behind_or_build_is_current (characters, not the guarantee).
 *
 * Voice rule (NEGOTIATION_PRINCIPLES.md): UI copy labels findings, never promises. Every user-facing string this type
 * produces sits in the nested Wording class, so a reword is one edit there.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services.Licensing;

namespace SQLTriage.Data.Services
{
    public class BuildCatalogueService
    {
        private readonly ILogger<BuildCatalogueService> _logger;
        private readonly IBundleAccessor? _bundle;
        // C6 (fix round 2, G2): production never pins a date, so every age, staleness, lifecycle and years-ago read takes
        // the clock at the call; a service process that runs past the 30-day threshold turns stale on time. Only the
        // FromJson(referenceDate) test seam pins one.
        private readonly DateTime? _pinnedReferenceDate;
        private DateTime ReferenceDate => _pinnedReferenceDate ?? DateTime.UtcNow.Date;

        // Lazy-loaded state — invalidated whenever the bundle state changes.
        private readonly object _lock = new();
        private BuildCatalogueData? _catalogue;
        private bool _loaded;
        // True when a catalogue text was present but could not be parsed (C13: "could not be read", not "loaded").
        private bool _unreadable;

        public BuildCatalogueService(ILogger<BuildCatalogueService> logger, IBundleAccessor bundle)
        {
            _logger = logger;
            _bundle = bundle ?? throw new ArgumentNullException(nameof(bundle));

            // Invalidate cached parse whenever a new bundle is loaded.
            _bundle.BundleStateChanged += (_, _) => { lock (_lock) { _loaded = false; _catalogue = null; _unreadable = false; } };
        }

        // Test seam: construct from an in-memory JSON payload without touching the bundle.
        // Mirrors GetData()'s behaviour — malformed JSON is logged and IsAvailable stays false.
        public static BuildCatalogueService FromJson(string catalogueJson, ILogger<BuildCatalogueService> logger)
            => FromJson(catalogueJson, logger, default);

        // Deterministic overload — pass a fixed referenceDate so lifecycle and age tests do not depend on the wall clock.
        // default (DateTime.MinValue) pins nothing: the service then reads the clock on every call, as in production.
        public static BuildCatalogueService FromJson(string catalogueJson, ILogger<BuildCatalogueService> logger, DateTime referenceDate)
        {
            var svc = new BuildCatalogueService(logger, referenceDate: referenceDate);
            svc.LoadFromJson(catalogueJson);
            return svc;
        }

        // Private constructor used by the FromJson test seam (no bundle needed).
        private BuildCatalogueService(ILogger<BuildCatalogueService> logger, DateTime referenceDate = default)
        {
            _logger = logger;
            _pinnedReferenceDate = referenceDate == default ? null : referenceDate;
        }

        public bool IsAvailable => GetData() != null;
        public string? LastUpdated => GetData()?.LastUpdated;

        // Staleness surface (#82): the shipped catalogue is a publish-time snapshot. Age is derived from the
        // catalogue's own "lastUpdated" stamp, never a hardcoded date, so it stays honest across builds.
        internal const int StaleThresholdDays = 30;

        /// <summary>
        /// Whole days between the catalogue's own "lastUpdated" timestamp and the reference
        /// date (pinned in tests; in production the clock, read on every call), or null if the catalogue is
        /// unavailable or the timestamp is missing/unparsable — never guessed.
        /// </summary>
        public int? AgeInDays
        {
            get
            {
                var stamp = ReferenceStamp(GetData());
                if (stamp is not { } parsed) return null;
                var days = (ReferenceDate.Date - parsed.Date).Days;
                return days < 0 ? 0 : days;
            }
        }

        /// <summary>True once the catalogue is older than the 30-day threshold, AND when its age is unknown (no catalogue,
        /// no stamp, or an unparseable stamp): an unknown age is stale (C3).</summary>
        public bool IsStale => AgeInDays is not { } age || age > StaleThresholdDays;

        private static DateTime? ReferenceStamp(BuildCatalogueData? data)
        {
            var stamp = data?.LastUpdated;
            if (string.IsNullOrWhiteSpace(stamp)) return null;
            if (!DateTime.TryParse(stamp, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                return null;
            return parsed.Date;
        }

        /// <summary>
        /// Returns the lazily-parsed catalogue from the bundle.
        /// Thread-safe; invalidated by BundleStateChanged.
        /// Returns null when catalogue is absent from the current bundle or cannot be parsed.
        /// </summary>
        private BuildCatalogueData? GetData()
        {
            // If this instance was constructed via FromJson (test seam), _bundle is null
            // and _catalogue is set directly — return it without trying the bundle path.
            if (_bundle is null)
                return _catalogue;

            lock (_lock)
            {
                if (_loaded)
                    return _catalogue;

                _loaded = true;
                _unreadable = false;
                var text = _bundle.GetText("Config/sql-build-catalogue.json");
                if (text is null)
                {
                    _logger.LogWarning(
                        "sql-build-catalogue.json not in current bundle (tier={Tier}). Patch level not assessed.",
                        _bundle.Tier);
                    _catalogue = null;
                    return null;
                }

                LoadFromJson(text);
                return _catalogue;
            }
        }

        private void LoadFromJson(string json)
        {
            try
            {
                _catalogue = JsonSerializer.Deserialize<BuildCatalogueData>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                _unreadable = _catalogue is null;
                _logger.LogInformation("Build catalogue loaded: last updated {Updated}, {VersionCount} versions",
                    _catalogue?.LastUpdated, _catalogue?.Versions?.Count ?? 0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to parse the build catalogue (sql-build-catalogue.json).");
                _catalogue = null;
                _unreadable = true;
            }
        }

        /// <summary>
        /// Judges a detected build (SERVERPROPERTY('ProductVersion')) with its SERVERPROPERTY('EngineEdition') against the
        /// catalogue. NEVER returns null: every input shape is an outcome (brief shape table B1-B14, C1-C4, L-order).
        /// The branch rule (brief section 8, C2) is applied as written: within a major, BASELINE = the highest RTM/SP row
        /// at or below the build; TRACK = CU when the build is at or above the baseline segment's lowest type-CU row,
        /// else GDR; BEHIND = rows of the same (baseline, track) with a higher build number. Rows are ordered and counted
        /// by BUILD NUMBER, never by date. The detected build is kept as detected, never rewritten to a catalogue row.
        /// </summary>
        public BuildStatus Lookup(string? detectedBuild, int? engineEdition)
        {
            var catalogue = GetData();
            var stamp = ReferenceStamp(catalogue);
            var status = new BuildStatus
            {
                DetectedBuild = detectedBuild?.Trim() ?? "",
                EngineEdition = engineEdition,
                ReferenceDate = stamp,
                ReferenceAgeDays = AgeInDays,
                ReferenceStale = IsStale,
                SourceRetrievedUtc = ParseDate(catalogue?.Sources?.RetrievedUtc),
            };

            if (catalogue is null)
            {
                status.Outcome = _unreadable ? BuildLookupOutcome.CatalogueUnreadable : BuildLookupOutcome.CatalogueUnavailable;
                return status;
            }
            if (string.IsNullOrWhiteSpace(detectedBuild))
            {
                status.Outcome = BuildLookupOutcome.VersionUnread;
                return status;
            }
            // B5 (C14): only Personal, Standard, Enterprise and Express (1-4) are serviced through the builds list.
            if (engineEdition is not { } edition)
            {
                status.Outcome = BuildLookupOutcome.EditionUnread;
                return status;
            }
            if (edition is < 1 or > 4)
            {
                status.Outcome = BuildLookupOutcome.CloudManaged;
                return status;
            }

            var detected = ParseBuild(status.DetectedBuild);
            var version = detected is null ? null : ResolveMajorVersion(status.DetectedBuild);
            if (detected is null || version is null || catalogue.Versions is null
                || !catalogue.Versions.TryGetValue(version, out var versionData) || versionData?.Builds is null)
            {
                status.Outcome = BuildLookupOutcome.NotInReference;
                return status;
            }

            status.MajorVersion = version;
            status.LifecycleStatus = ComputeLifecycleStatus(versionData, ReferenceDate);
            status.MainstreamSupportEnds = versionData.MainstreamSupportEnds;
            status.ExtendedSupportEnds = versionData.ExtendedSupportEnds;
            status.FixListPublished = !string.IsNullOrWhiteSpace(versionData.FixSheet);

            // L-order: by build number, never by date.
            var rows = versionData.Builds
                .Select(b => (Row: b, Key: ParseBuild(b.Build)))
                .Where(x => x.Key is not null)
                .Select(x => (x.Row, Key: x.Key!))
                .OrderBy(x => x.Key, BuildKeyComparer.Instance)
                .ToList();
            if (rows.Count == 0)
            {
                status.Outcome = BuildLookupOutcome.NotInReference;
                return status;
            }
            if (Cmp(detected, rows[0].Key) < 0)
            {
                // B11: older than every build of its major (a CTP or RC).
                status.Outcome = BuildLookupOutcome.OlderThanReference;
                return status;
            }

            static bool IsBaseline(BuildEntryData r) =>
                string.Equals(r.Type, "RTM", StringComparison.OrdinalIgnoreCase) || string.Equals(r.Type, "SP", StringComparison.OrdinalIgnoreCase);
            var baselines = rows.Where(x => IsBaseline(x.Row)).ToList();
            var baseline = baselines.LastOrDefault(b => Cmp(b.Key, detected) <= 0);
            if (baseline.Row is null) baseline = rows[0];   // a list whose first row is not typed RTM: its first row is the baseline
            var nextBaseline = baselines.FirstOrDefault(b => Cmp(b.Key, baseline.Key) > 0);
            var segment = rows.Where(x => Cmp(x.Key, baseline.Key) >= 0
                                       && (nextBaseline.Row is null || Cmp(x.Key, nextBaseline.Key) < 0)).ToList();
            var firstCu = segment.FirstOrDefault(x => string.Equals(x.Row.Type, "CU", StringComparison.OrdinalIgnoreCase));
            var onCu = firstCu.Row is not null && Cmp(detected, firstCu.Key) >= 0;
            var cuRows = segment.Where(x => firstCu.Row is not null && Cmp(x.Key, firstCu.Key) >= 0).ToList();
            var gdrRows = segment.Where(x => !ReferenceEquals(x.Row, baseline.Row)
                                          && (firstCu.Row is null || Cmp(x.Key, firstCu.Key) < 0)).ToList();
            var track = onCu ? cuRows : gdrRows;

            var exact = rows.FirstOrDefault(x => Cmp(x.Key, detected) == 0);
            var matched = exact;
            if (matched.Row is null) matched = track.LastOrDefault(x => Cmp(x.Key, detected) <= 0);
            if (matched.Row is null) matched = baseline;
            var behind = track.Where(x => Cmp(x.Key, detected) > 0).Select(x => x.Row).ToList();
            var latestOnTrack = track.Count > 0 ? track[^1].Row : baseline.Row;

            status.Outcome = BuildLookupOutcome.Assessed;
            status.ExactBuildKnown = exact.Row is not null;
            // B3a (fix round 2, G3): newer than the newest row of ITS TRACK (or the baseline when the track is empty), not
            // only the major's newest row: OLD2017's next GDR sits above every RTM + GDR row and below 14.0.3xxx. An exact
            // row never reads newer: its track holds it (the segment is split at firstCu, so every row is on one track).
            status.NewerThanReference = Cmp(detected, (track.Count > 0 ? track[^1] : baseline).Key) > 0;
            status.BaselineBuild = baseline.Row.Build.Trim();
            status.BaselineLabel = baseline.Row.Label;
            status.Track = onCu ? PatchTrack.Cu : PatchTrack.Gdr;
            status.MatchedBuild = matched.Row.Build.Trim();
            status.MatchedLabel = matched.Row.Label;
            status.MatchedReleaseDate = matched.Row.ReleaseDate;
            status.LatestOnTrackBuild = latestOnTrack.Build.Trim();
            status.LatestOnTrackLabel = latestOnTrack.Label;
            status.LatestOnTrackReleaseDate = latestOnTrack.ReleaseDate;
            status.UpdatesBehind = behind.Count;
            // G6 (fix round 2): days only from the installed build's own row; a nearest-lower row's date is not its date.
            status.DaysBehind = exact.Row is not null && behind.Count > 0
                                && latestOnTrack.ReleaseDate is { } l && matched.Row.ReleaseDate is { } m
                ? Math.Max(0, (l - m).Days) : null;
            status.MatchedReleasedYearsAgo = matched.Row.ReleaseDate is { } rd ? (ReferenceDate.Date - rd.Date).Days / 365 : null;
            if (!onCu && cuRows.Count > 0)
            {
                status.CuBranchLatestBuild = cuRows[^1].Row.Build.Trim();
                status.CuBranchLatestLabel = cuRows[^1].Row.Label;
            }
            // B12: a newer service pack = the first baseline of the highest service-pack level above this baseline's
            // level. A same-level sibling (2016 'SP3 Azure Connect Feature Pack') is never a successor (B13).
            var level = ServicePackLevel(baseline.Row.Label);
            var higher = baselines.Where(b => ServicePackLevel(b.Row.Label) > level).ToList();
            if (higher.Count > 0)
            {
                var top = higher.Max(b => ServicePackLevel(b.Row.Label));
                var sp = higher.First(b => ServicePackLevel(b.Row.Label) == top).Row;
                status.NewerServicePackBuild = sp.Build.Trim();
                status.NewerServicePackLabel = sp.Label;
            }

            foreach (var r in behind)
            {
                status.MissedUpdates.Add(new MissedUpdate
                {
                    Build = r.Build.Trim(), Label = r.Label, ReleaseDate = r.ReleaseDate, Kb = r.Kb,
                    FixCount = r.Fixes?.Count ?? 0,
                });
                if (!status.FixListPublished) continue;
                if (r.Fixes is not { Count: > 0 }) { status.MissedUpdatesWithoutFixes++; continue; }
                var fromGdr = (r.Label?.IndexOf("GDR", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0
                           || string.Equals(r.Type, "GDR", StringComparison.OrdinalIgnoreCase);
                foreach (var f in r.Fixes)
                {
                    var fix = new MissedFix
                    {
                        Build = r.Build.Trim(), Label = r.Label, Description = f.Description, Kb = f.Kb, KbUrl = f.KbUrl,
                        Component = NormaliseSpace(f.Component), FromGdr = fromGdr,
                    };
                    status.MissedFixes.Add(fix);
                }
            }
            return status;
        }

        /// <summary>The sentence pieces for one server's patch level: THE one producer of patch-level text (see the
        /// invariant at the top of this file). Convenience over <see cref="Lookup"/>.</summary>
        public BuildDescription DescribeServer(string? productVersion, int? engineEdition) => Describe(Lookup(productVersion, engineEdition));

        /// <summary>The words for a caller that has no catalogue service at all (a construction without DI): the reference
        /// could not be loaded. Never silence (C4).</summary>
        public static BuildDescription DescribeNoCatalogue() =>
            Describe(new BuildStatus { Outcome = BuildLookupOutcome.CatalogueUnavailable, ReferenceStale = true });

        /// <summary>
        /// THE one function that turns a lookup result into the words every surface shows: the Servers card line, the
        /// patch modal's rows, its risk story and fix summary, and the SQL Assessment LatestCU row's message.
        /// Census: SQLTriage.Tests.BuildStatusReadCensusTests (every reader of BuildStatus is this type or marked).
        /// </summary>
        public static BuildDescription Describe(BuildStatus s)
        {
            var d = new BuildDescription { Version = s.MajorVersion.Length > 0 ? Wording.Version(s.MajorVersion) : "" };
            var refNote = s.Outcome is BuildLookupOutcome.CatalogueUnavailable or BuildLookupOutcome.CatalogueUnreadable
                ? null
                : s.ReferenceDate is not { } refDate ? Wording.ReferenceUndated
                : s.ReferenceStale ? Wording.ReferenceStale(s.ReferenceAgeDays ?? 0, refDate)
                : Wording.ReferenceDated(refDate);
            d.ReferenceNote = refNote;
            d.ReferenceIsWarning = s.ReferenceStale && refNote is not null;
            if (s.SourceRetrievedUtc is { } retrieved) d.Source = Wording.Source(retrieved);

            string? notAssessed = s.Outcome switch
            {
                BuildLookupOutcome.CatalogueUnavailable => Wording.CatalogueNotLoaded,
                BuildLookupOutcome.CatalogueUnreadable => Wording.CatalogueNotRead,
                BuildLookupOutcome.VersionUnread => Wording.VersionUnread,
                BuildLookupOutcome.EditionUnread => Wording.EditionUnread,
                BuildLookupOutcome.CloudManaged => Wording.CloudManaged(s.EngineEdition ?? 0),
                BuildLookupOutcome.NotInReference => Wording.NotInReference(s.DetectedBuild),
                BuildLookupOutcome.OlderThanReference => Wording.OlderThanReference(s.DetectedBuild),
                _ => null,
            };
            if (notAssessed is not null)
            {
                d.Verdict = PatchVerdict.NotAssessed;
                d.Headline = notAssessed;
                d.EngineMessage = Wording.Join(notAssessed, refNote);
                d.Summary = d.EngineMessage;
                d.RiskStory = d.EngineMessage;
                d.StateCss = "unknown";
                return d;
            }

            var track = Wording.Track(s.Track);
            var latest = Wording.Latest(s.LatestOnTrackBuild, s.LatestOnTrackLabel, s.LatestOnTrackReleaseDate);
            var notes = new List<string>();
            if (!s.ExactBuildKnown && !s.NewerThanReference)
                notes.Add(Wording.ExactBuildNotInReference(s.MatchedBuild, s.MatchedLabel));
            if (s.CuBranchLatestBuild is not null)
                notes.Add(Wording.CuBranchExists(s.CuBranchLatestLabel, s.CuBranchLatestBuild));
            if (s.NewerServicePackBuild is not null)
                notes.Add(Wording.NewerServicePack(s.NewerServicePackLabel, s.NewerServicePackBuild));
            d.Notes = notes;

            if (s.NewerThanReference)
            {
                // B3: the detected build is kept; nothing is counted against a list that does not know it.
                d.Verdict = PatchVerdict.CannotTell;
                d.Headline = Wording.NewerThanReference(s.DetectedBuild, s.ReferenceDate);
            }
            else if (s.UpdatesBehind > 0)
            {
                d.Verdict = PatchVerdict.Behind;
                d.Headline = Wording.UpdatesBehind(s.UpdatesBehind);
            }
            else if (!s.ExactBuildKnown || s.ReferenceStale)
            {
                d.Verdict = PatchVerdict.CannotTell;
                d.Headline = Wording.NoNewerKnown(s.ReferenceDate);
            }
            else
            {
                d.Verdict = PatchVerdict.NoNewerKnown;
                d.Headline = Wording.NoNewerKnown(s.ReferenceDate);
            }

            var branchLine = s.NewerThanReference ? d.Headline : Wording.BehindOnBranch(s.UpdatesBehind, track, latest);
            d.EngineMessage = Wording.Join(Wording.BuildPrefix(s.DetectedBuild) + branchLine,
                notes.Count > 0 ? string.Join("; ", notes) : null, refNote);

            d.Lifecycle = Wording.Lifecycle(s.LifecycleStatus, s.MainstreamSupportEnds, s.ExtendedSupportEnds);
            d.LifecycleCss = s.LifecycleStatus.ToString().ToLowerInvariant();
            d.StateCss = d.Verdict switch
            {
                PatchVerdict.Behind => "behind",
                PatchVerdict.NoNewerKnown => "nonewer",
                _ => "cannottell",
            };
            d.CanOpenDetail = true;

            d.Details.Add((Wording.InstalledLabel, Wording.Installed(s.DetectedBuild, s.ExactBuildKnown ? s.MatchedLabel : null,
                s.ExactBuildKnown ? s.MatchedReleaseDate : null)));
            d.Details.Add((Wording.LatestLabel, latest));
            d.Details.Add((Wording.BranchLabel, Wording.BranchDetail(track, s.BaselineLabel)));
            d.Details.Add((Wording.BehindLabel, s.NewerThanReference ? Wording.NotCounted : Wording.BehindDetail(s.UpdatesBehind, s.DaysBehind)));
            if (refNote is not null) d.Details.Add((Wording.ReferenceLabel, refNote));

            foreach (var u in s.MissedUpdates)
                d.MissedUpdates.Add(new DescribedUpdate(u.Build ?? "", u.Label ?? "", Wording.Date(u.ReleaseDate), u.Kb ?? ""));

            // F2/F4/F5: the fix list for the missed set. No CVE and no severity: the source carries neither.
            if (s.UpdatesBehind > 0 && !s.NewerThanReference)
            {
                if (!s.FixListPublished)
                    d.FixLines.Add(Wording.NoFixListForVersion);
                else
                {
                    d.FixLines.Add(Wording.FixCount(s.MissedFixes.Count));
                    var byArea = s.MissedFixes
                        .GroupBy(f => string.IsNullOrWhiteSpace(f.Component) ? Wording.NoArea : f.Component!, StringComparer.OrdinalIgnoreCase)
                        .Select(g => (Area: g.Key, Count: g.Count()))
                        .OrderByDescending(g => g.Count).ThenBy(g => g.Area, StringComparer.Ordinal)
                        .ToList();
                    if (byArea.Count > 0)
                        d.FixLines.Add(Wording.ByArea(byArea.Take(5).ToList(), byArea.Skip(5).Sum(g => g.Count)));
                    var gdr = s.MissedFixes.Where(f => f.FromGdr).ToList();
                    if (gdr.Count > 0) d.FixLines.Add(Wording.GdrFixCount(gdr.Count));
                    if (s.MissedUpdatesWithoutFixes > 0) d.FixLines.Add(Wording.NoFixesFor(s.MissedUpdatesWithoutFixes));
                    foreach (var f in gdr)
                        d.GdrFixes.Add(new DescribedFix(f.Description ?? "", f.Kb ?? "",
                            f.KbUrl is { } url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : "",
                            f.Build ?? "", f.Label ?? ""));
                }
            }

            var summary = new List<string?>
            {
                s.NewerThanReference ? d.Headline + "." : Wording.ServerSentence(s.UpdatesBehind, track),
                Wording.InstalledSentence(s.DetectedBuild, s.ExactBuildKnown ? s.MatchedLabel : null),
                Wording.LatestSentence(latest),
            };
            summary.AddRange(d.FixLines);
            summary.AddRange(notes.Select(n => Wording.Capital(n) + "."));
            summary.Add(refNote is null ? null : Wording.Capital(refNote) + ".");
            summary.Add(d.Source);
            d.Summary = string.Join(" ", summary.Where(x => !string.IsNullOrWhiteSpace(x)));

            var risk = new List<string?> { Wording.LifecycleRisk(s.LifecycleStatus) };
            risk.Add(d.Verdict switch
            {
                PatchVerdict.Behind => Wording.ServerSentence(s.UpdatesBehind, track) + (s.DaysBehind is { } days ? " " + Wording.DaysSentence(days) : ""),
                _ => Wording.Capital(d.Headline) + ".",
            });
            if (s.MatchedReleasedYearsAgo is > 5 && s.ExactBuildKnown) risk.Add(Wording.AgeSentence(s.MatchedReleasedYearsAgo.Value));
            if (d.ReferenceIsWarning) risk.Add(Wording.Capital(refNote!) + ".");
            d.RiskStory = string.Join(" ", risk.Where(x => !string.IsNullOrWhiteSpace(x)));
            return d;
        }

        // ── parsing helpers (owned by this type) ──

        private static int[]? ParseBuild(string? build)
        {
            if (string.IsNullOrWhiteSpace(build)) return null;
            var parts = build.Trim().Split('.');
            var key = new int[parts.Length];
            for (var i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out key[i])) return null;
            return key;
        }

        /// <summary>Negative if a &lt; b, zero if equal, positive if a &gt; b; missing trailing parts read as 0
        /// (so '10.00.1600.22' equals '10.0.1600.22' and '16.0.4115' is below '16.0.4115.5').</summary>
        private static int Cmp(int[] a, int[] b)
        {
            var len = Math.Max(a.Length, b.Length);
            for (var i = 0; i < len; i++)
            {
                var av = i < a.Length ? a[i] : 0;
                var bv = i < b.Length ? b[i] : 0;
                if (av != bv) return av.CompareTo(bv);
            }
            return 0;
        }

        private sealed class BuildKeyComparer : IComparer<int[]>
        {
            internal static readonly BuildKeyComparer Instance = new();
            public int Compare(int[]? x, int[]? y) => Cmp(x!, y!);
        }

        private static string? ResolveMajorVersion(string detectedBuild)
        {
            // e.g. "16.0.4115.5" => "2022"
            var parts = detectedBuild.Split('.');
            if (!int.TryParse(parts[0], out var major)) return null;
            return major switch
            {
                17 => "2025",
                16 => "2022",
                15 => "2019",
                14 => "2017",
                13 => "2016",
                12 => "2014",
                11 => "2012",
                10 when parts.Length > 1 && int.TryParse(parts[1], out var minor) && minor == 50 => "2008R2",
                10 => "2008",
                _ => null,
            };
        }

        /// <summary>0 for RTM, n for SPn (from the label's leading token), -1 when the label names neither.</summary>
        private static int ServicePackLevel(string? label)
        {
            var t = (label ?? "").Trim();
            if (t.StartsWith("RTM", StringComparison.OrdinalIgnoreCase)) return 0;
            if (t.Length > 2 && t.StartsWith("SP", StringComparison.OrdinalIgnoreCase) && char.IsDigit(t[2])) return t[2] - '0';
            return -1;
        }

        private static string? NormaliseSpace(string? s) =>
            s is null ? null : string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();

        private static DateTime? ParseDate(string? s) =>
            !string.IsNullOrWhiteSpace(s) && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var p) ? p : null;

        private static LifecycleStatusKind ComputeLifecycleStatus(BuildCatalogueVersionData v, DateTime referenceDate)
        {
            if (v.MainstreamSupportEnds is null && v.ExtendedSupportEnds is null) return LifecycleStatusKind.Unknown;
            if (v.ExtendedSupportEnds is { } ext && ext < referenceDate) return LifecycleStatusKind.OutOfSupport;
            if (v.MainstreamSupportEnds is { } main && main < referenceDate) return LifecycleStatusKind.ExtendedSupportOnly;
            if (v.MainstreamSupportEnds is { } main2 && (main2 - referenceDate).TotalDays < 365) return LifecycleStatusKind.MainstreamEndingSoon;
            return LifecycleStatusKind.Mainstream;
        }

        /// <summary>
        /// EVERY user-facing patch-level string, in one place: a reword is one edit here. The shape follows the wording
        /// proposed to Adrian through the hub (brief Input F); "updates behind", never "CUs behind" (Q3 ruling). Labels,
        /// never promises. The phrase tripwire in BuildStatusReadCensusTests keeps the retired phrases out of the product.
        /// </summary>
        internal static class Wording
        {
            internal const string DateFormat = "yyyy-MM-dd";
            internal static string Date(DateTime? d) => d?.ToString(DateFormat, CultureInfo.InvariantCulture) ?? "date not listed";

            internal const string CatalogueNotLoaded = "patch level not assessed: the build reference could not be loaded";
            internal const string CatalogueNotRead = "patch level not assessed: the build reference could not be read";
            internal const string VersionUnread = "patch level not assessed: the server version could not be read";
            internal const string EditionUnread = "patch level not assessed: the server's engine edition could not be read";
            internal static string CloudManaged(int edition) =>
                $"cloud-managed or not a boxed SQL Server (engine edition {edition}): no patch level to assess";
            internal static string NotInReference(string build) => $"build {build} is not in the build reference";
            internal static string OlderThanReference(string build) => $"build {build} is older than every build in the reference (pre-release?)";
            internal static string NewerThanReference(string build, DateTime? refDate) =>
                $"build {build} is newer than the build reference ({(refDate is null ? "undated" : "dated " + Date(refDate))}): refresh it";

            internal const string ReferenceUndated = "build reference has no date";
            internal static string ReferenceStale(int days, DateTime date) => $"build reference is {days} days old (dated {Date(date)})";
            internal static string ReferenceDated(DateTime date) => $"build reference dated {Date(date)}";
            internal static string Source(DateTime retrieved) => $"Source: Microsoft SQL Server builds list, retrieved {Date(retrieved)}.";

            internal static string Version(string major) => "SQL " + major;
            internal static string Track(PatchTrack t) => t == PatchTrack.Cu ? "CU" : "GDR";
            internal static string UpdatesBehind(int n) => n == 1 ? "1 update behind" : $"{n} updates behind";
            internal static string NoNewerKnown(DateTime? refDate) =>
                refDate is null ? "no newer update known (the build reference has no date)" : $"no newer update known as of {Date(refDate)}";
            internal static string Latest(string? build, string? label, DateTime? date) =>
                $"{build} ({(string.IsNullOrWhiteSpace(label) ? "" : label + ", ")}{Date(date)})";
            internal static string BehindOnBranch(int n, string track, string latest) =>
                $"{UpdatesBehind(n)} on the {track} branch; latest {latest}";
            internal static string BuildPrefix(string build) => $"Build {build}: ";
            internal static string ExactBuildNotInReference(string? nearest, string? label) =>
                $"exact build not in the reference (nearest lower: {nearest}{(string.IsNullOrWhiteSpace(label) ? "" : ", " + label)})";
            internal static string CuBranchExists(string? label, string? build) => $"a CU branch exists (latest {label}, {build})";
            internal static string NewerServicePack(string? label, string? build) => $"a newer service pack exists ({label}, {build})";

            internal static string ServerSentence(int n, string track) => $"This server is {UpdatesBehind(n)} on the {track} branch.";
            internal static string InstalledSentence(string build, string? label) =>
                $"Installed: {build}{(string.IsNullOrWhiteSpace(label) ? "" : " (" + label + ")")}.";
            internal static string LatestSentence(string latest) => $"Latest: {latest}.";
            internal static string DaysSentence(int days) => $"The newest of them was released {days} days after the installed build.";
            internal static string AgeSentence(int years) => $"The installed build was released about {years} years ago.";

            internal const string NoFixListForVersion = "Microsoft publishes no fix list for this version in its builds file.";
            internal static string FixCount(int n) => n == 1
                ? "Microsoft lists 1 fix in the updates you are missing."
                : $"Microsoft lists {n} fixes in the updates you are missing.";
            internal const string NoArea = "no area named";
            internal static string ByArea(IReadOnlyList<(string Area, int Count)> top, int other) =>
                "By area: " + string.Join(", ", top.Select(a => $"{a.Area} {a.Count}")) + (other > 0 ? $", other areas {other}" : "") + ".";
            internal static string GdrFixCount(int n) =>
                $"{n} of them shipped in a security update (GDR); each is listed below with its Microsoft KB link.";
            internal static string NoFixesFor(int n) => $"Microsoft lists no fixes for {n} of the missed updates.";

            internal const string CheckDisplayName = "SQL Server patch level";
            internal const string CheckDescription =
                "The installed build judged against the build reference SQLTriage carries (Microsoft's SQL Server builds list), on the server's own branch.";
            internal const string CheckCategory = "Security, UpdateIssues";

            internal const string InstalledLabel = "Installed:";
            internal const string LatestLabel = "Latest on this branch:";
            internal const string BranchLabel = "Branch:";
            internal const string BehindLabel = "Behind by:";
            internal const string ReferenceLabel = "Build reference:";
            internal const string NotCounted = "not counted: the build is newer than the reference";
            internal static string Installed(string build, string? label, DateTime? date) =>
                label is null ? build : $"{build} ({label}, {Date(date)})";
            internal static string BranchDetail(string track, string? baseline) => $"{track} branch of {baseline}";
            internal static string BehindDetail(int n, int? days) =>
                UpdatesBehind(n) + (days is { } d ? $", newest released {d} days after the installed build" : "");

            internal static string Lifecycle(LifecycleStatusKind k, DateTime? mainstream, DateTime? extended) => k switch
            {
                LifecycleStatusKind.Mainstream => $"Mainstream support (ends {Date(mainstream)})",
                LifecycleStatusKind.MainstreamEndingSoon => $"Mainstream support ending soon (ends {Date(mainstream)})",
                LifecycleStatusKind.ExtendedSupportOnly => $"Extended support only (mainstream ended {Date(mainstream)}, extended ends {Date(extended)})",
                LifecycleStatusKind.OutOfSupport => $"Out of support (extended support ended {Date(extended)})",
                _ => "Support dates unknown: the build reference lists none for this version",
            };
            internal static string? LifecycleRisk(LifecycleStatusKind k) => k switch
            {
                LifecycleStatusKind.OutOfSupport => "Out of Microsoft support: extended support for this version has ended.",
                LifecycleStatusKind.ExtendedSupportOnly => "In Extended Support only: Microsoft still issues security updates and no feature work or design changes.",
                LifecycleStatusKind.MainstreamEndingSoon => "Mainstream support ends within 12 months.",
                _ => null,
            };

            internal static string Join(params string?[] parts) => string.Join("; ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
            internal static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        }
    }

    /// <summary>What a lookup could say. Only <see cref="Assessed"/> carries a branch and a count.</summary>
    public enum BuildLookupOutcome
    {
        Assessed,
        CatalogueUnavailable,
        CatalogueUnreadable,
        VersionUnread,
        EditionUnread,
        CloudManaged,
        NotInReference,
        OlderThanReference,
    }

    public enum PatchTrack { None, Cu, Gdr }

    /// <summary>How a description reads: Behind (a finding), NoNewerKnown (an exact build, 0 behind, a fresh reference),
    /// CannotTell (0 behind or newer, but the reference cannot vouch for it), NotAssessed.</summary>
    public enum PatchVerdict { NotAssessed, Behind, NoNewerKnown, CannotTell }

    public enum LifecycleStatusKind
    {
        Mainstream,
        MainstreamEndingSoon,
        ExtendedSupportOnly,
        OutOfSupport,
        /// <summary>The reference carries no lifecycle dates for the version: never read as Mainstream.</summary>
        Unknown,
    }

    /// <summary>
    /// The lookup result. Read ONLY by <see cref="BuildCatalogueService"/> (Describe) or a member marked
    /// [ReadsBuildStatus("why")]: census SQLTriage.Tests.BuildStatusReadCensusTests.
    /// </summary>
    public sealed class BuildStatus
    {
        public BuildLookupOutcome Outcome { get; set; }
        /// <summary>The build as the server reported it (trimmed). Never rewritten to a catalogue row (B3).</summary>
        public string DetectedBuild { get; set; } = "";
        public int? EngineEdition { get; set; }
        public string MajorVersion { get; set; } = "";
        public bool ExactBuildKnown { get; set; }
        public bool NewerThanReference { get; set; }
        public string? BaselineBuild { get; set; }
        public string? BaselineLabel { get; set; }
        public PatchTrack Track { get; set; }
        /// <summary>The exact row, or the nearest lower row on the same track (B4), or the baseline.</summary>
        public string? MatchedBuild { get; set; }
        public string? MatchedLabel { get; set; }
        public DateTime? MatchedReleaseDate { get; set; }
        public int? MatchedReleasedYearsAgo { get; set; }
        public string? LatestOnTrackBuild { get; set; }
        public string? LatestOnTrackLabel { get; set; }
        public DateTime? LatestOnTrackReleaseDate { get; set; }
        public string? CuBranchLatestBuild { get; set; }
        public string? CuBranchLatestLabel { get; set; }
        public string? NewerServicePackBuild { get; set; }
        public string? NewerServicePackLabel { get; set; }
        public int UpdatesBehind { get; set; }
        /// <summary>Only when both release dates exist (L-order); never computed from a missing date.</summary>
        public int? DaysBehind { get; set; }
        public List<MissedUpdate> MissedUpdates { get; set; } = new();
        public bool FixListPublished { get; set; }
        public List<MissedFix> MissedFixes { get; set; } = new();
        public int MissedUpdatesWithoutFixes { get; set; }
        public LifecycleStatusKind LifecycleStatus { get; set; }
        public DateTime? MainstreamSupportEnds { get; set; }
        public DateTime? ExtendedSupportEnds { get; set; }
        public DateTime? ReferenceDate { get; set; }
        public int? ReferenceAgeDays { get; set; }
        public bool ReferenceStale { get; set; }
        public DateTime? SourceRetrievedUtc { get; set; }
    }

    public sealed class MissedUpdate
    {
        public string? Build { get; set; }
        public string? Label { get; set; }
        public DateTime? ReleaseDate { get; set; }
        public string? Kb { get; set; }
        public int FixCount { get; set; }
    }

    /// <summary>One fix Microsoft lists for a missed update. No CVE, no severity: the builds workbook carries neither.</summary>
    public sealed class MissedFix
    {
        public string? Build { get; set; }
        public string? Label { get; set; }
        public string? Description { get; set; }
        public string? Kb { get; set; }
        public string? KbUrl { get; set; }
        public string? Component { get; set; }
        public bool FromGdr { get; set; }
    }

    /// <summary>The words for one server's patch level, produced only by <see cref="BuildCatalogueService.Describe"/>.</summary>
    public sealed class BuildDescription
    {
        public PatchVerdict Verdict { get; set; }
        /// <summary>"SQL 2022", or empty when the major is unknown.</summary>
        public string Version { get; set; } = "";
        /// <summary>The one-line card text.</summary>
        public string Headline { get; set; } = "";
        public string? ReferenceNote { get; set; }
        public bool ReferenceIsWarning { get; set; }
        public string? Lifecycle { get; set; }
        public string LifecycleCss { get; set; } = "unknown";
        public string StateCss { get; set; } = "unknown";
        public bool CanOpenDetail { get; set; }
        /// <summary>The message of the SQL Assessment LatestCU row (it carries the detected build, so the multi-server merge
        /// keeps one row per distinct build and branch).</summary>
        public string EngineMessage { get; set; } = "";
        public string Summary { get; set; } = "";
        public string RiskStory { get; set; } = "";
        public string? Source { get; set; }
        public List<string> Notes { get; set; } = new();
        public List<(string Label, string Value)> Details { get; set; } = new();
        public List<string> FixLines { get; set; } = new();
        public List<DescribedUpdate> MissedUpdates { get; set; } = new();
        public List<DescribedFix> GdrFixes { get; set; } = new();
    }

    public sealed record DescribedUpdate(string Build, string Label, string Date, string Kb);
    public sealed record DescribedFix(string Description, string Kb, string KbUrl, string Build, string Label);

    // ── JSON model (matches Config/sql-build-catalogue.json) ──

    internal class BuildCatalogueData
    {
        public string? LastUpdated { get; set; }
        public BuildCatalogueSources? Sources { get; set; }
        public Dictionary<string, BuildCatalogueVersionData>? Versions { get; set; }
    }

    internal class BuildCatalogueSources
    {
        public string? XlsxUrl { get; set; }
        public string? XlsxResolvedUrl { get; set; }
        public string? RetrievedUtc { get; set; }
        public string? Reverify { get; set; }
    }

    internal class BuildCatalogueVersionData
    {
        public int MajorBuild { get; set; }
        public DateTime? MainstreamSupportEnds { get; set; }
        public DateTime? ExtendedSupportEnds { get; set; }
        public string? LatestBuild { get; set; }
        public DateTime? LatestReleaseDate { get; set; }
        public string? Sheet { get; set; }
        public string? FixSheet { get; set; }
        public string? LifecycleUrl { get; set; }
        public string? LifecycleListing { get; set; }
        public string? LifecycleRetrievedUtc { get; set; }
        public List<BuildEntryData>? Builds { get; set; }
    }

    internal class BuildEntryData
    {
        public string Build { get; set; } = "";
        public string? Label { get; set; }
        public string? Kb { get; set; }
        public DateTime? ReleaseDate { get; set; }
        public string? Type { get; set; }
        public List<BuildFixData>? Fixes { get; set; }
    }

    internal class BuildFixData
    {
        public long? Id { get; set; }
        public string? Kb { get; set; }
        public string? KbUrl { get; set; }
        public string? Description { get; set; }
        public string? Feature { get; set; }
        public string? Component { get; set; }
    }
}
