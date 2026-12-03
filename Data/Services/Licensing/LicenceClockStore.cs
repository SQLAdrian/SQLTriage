/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>
/// INV-L4 (lane licence-leases-and-revocation; Adrian's 10-10 rule, option (b); Q7 confirmed (a)): the ONE licence
/// clock. Every licence time decision (the lease window, the legacy licenseExpiryUtc compare, the demo expiry and its
/// text twin) reads <see cref="EffectiveNowUtc"/> = max(clock, highWater - 48 h), never a bare DateTime.UtcNow.
/// Census: LicenceClockReadCensusTests (Roslyn, every DateTime.UtcNow / DateTimeOffset.UtcNow read in
/// Data/Services/Licensing). Behaviour: LicenceClockRollbackTests.
/// </summary>
public sealed class LicenceClock
{
    /// <summary>How far the PC clock may sit behind the high-water mark before the mark decides (the 48 h term).</summary>
    public static readonly TimeSpan RollbackAllowance = TimeSpan.FromHours(48);

    public static readonly TimeSpan WipeHoldRunningTime = TimeSpan.FromHours(24);

    /// <summary>Wall time advancing more than running time plus this, between two checks in one process, is a clock jump.</summary>
    public static readonly TimeSpan ClockJumpThreshold = TimeSpan.FromHours(1);

    private readonly object _gate = new();
    private DateTime _highWaterUtc = DateTime.MinValue;

    /// <summary>The one time source. TimeProvider.System in every shipped composition; tests set it through
    /// LicenseService.TimeProviderForTests.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>The PC clock, read through the seam.</summary>
    public DateTime UtcNow => Time.GetUtcNow().UtcDateTime;

    /// <summary>max(stored mark, every signed time seen on the last pass); MinValue before any pass.</summary>
    public DateTime HighWaterUtc { get { lock (_gate) return _highWaterUtc; } }

    /// <summary>The instant every licence decision uses.</summary>
    public DateTime EffectiveNowUtc => Effective(UtcNow, HighWaterUtc);

    /// <summary>True when the PC clock is further behind the mark than <see cref="RollbackAllowance"/>.</summary>
    public bool IsBehind => EffectiveNowUtc > UtcNow;

    /// <summary>max(clock, highWater - 48 h). A MinValue mark (nothing seen yet) leaves the clock as it is.</summary>
    public static DateTime Effective(DateTime clockUtc, DateTime highWaterUtc)
    {
        if (highWaterUtc <= DateTime.MinValue + RollbackAllowance) return clockUtc;
        var floor = highWaterUtc - RollbackAllowance;
        return clockUtc >= floor ? clockUtc : floor;
    }

    internal void PublishHighWater(DateTime highWaterUtc)
    {
        lock (_gate) _highWaterUtc = highWaterUtc;
    }
}

/// <summary>
/// saved licence key is removed only after <see cref="LicenceClock.WipeHoldRunningTime"/> of SQLTriage RUNNING time
/// (monotonic deltas between checks, persisted, never the wall clock) while the condition still holds. JumpSeen: a
/// check saw the wall clock leap ahead of running time by more than <see cref="LicenceClock.ClockJumpThreshold"/>.
/// Acknowledged only hides the card's message; it never touches the hold. StartedUtc is the licence clock's effective
/// now when the hold started: the hold notice's once-only key (LicenceNoticeTests). Guard: LeaseWipeHoldTests.
/// </summary>
public sealed record WipeHold(string LicenseId, double AccumulatedSeconds, bool JumpSeen, bool Acknowledged,
    DateTime? StartedUtc = null);

/// <summary>
/// INV-L10 (lane licence-leases-and-revocation, stage 2 A): the latest VERIFIED lease seen for one licence id, kept as
/// its signed ENVELOPE bytes exactly as they were on disk. It is never trusted as stored: every check re-verifies it
/// through LeaseFileReader.Read, the same path a file takes, and an entry that does not verify is ignored and logged.
/// Guard: LeaseUnlockTests (the cache cases).
/// </summary>
public sealed record CachedLease(string LicenseId, byte[] Envelope);

/// <summary>The three licence-lease notices the alert engine sends (AlertEvaluationService.NotifyLicence).</summary>
public enum LicenceNoticePhase { EndingSoon, Stopped, HoldStarted }

/// <summary>One sent licence notice: (licence id, phase, key). Its presence in the store means "already sent".</summary>
public sealed record LicenceNoticeMarker(string LicenseId, LicenceNoticePhase Phase, DateTime KeyUtc);

/// <summary>Why the saved licence key was removed (INV-L12): stored as "revoked" or "lapsed".</summary>
public enum LicenceWipeReason { Revoked, Lapsed }

/// <summary>
/// INV-L12 (lane licence-leases-and-revocation, fix brief v3): the saved licence key WAS removed, by a revocation or by a
/// lapse whose 24 h hold ran out. Written by LicenseService at the wipe, only when the wipe landed. On a later pass
/// with no saved licence it makes the card's notice LeaseWording.Revoked and rebuilds the key-removed alert's snapshot,
/// so the reason survives a restart. Cleared by the next pass whose saved key opens a bundle (a new activation).
/// <see cref="LicenseId"/> is the LEASED licence's id, null for a legacy bundle (which sends no licence alert);
/// <see cref="AtUtc"/> is the licence clock's effective now at the wipe, to the whole second. Guard: LeaseUnlockTests
/// (the restart cases), LicenceNoticeTests.A_Stop_notice_survives_a_restart_before_the_watchdog_tick.
/// </summary>
public sealed record LicenceWipeRecord(string? LicenseId, string Customer, LicenceWipeReason Reason, DateTime AtUtc);

/// <summary>What <see cref="LicenceClockStore"/> holds (INV-L5). <see cref="Cached"/>, <see cref="Notices"/> and
/// <see cref="Wiped"/> may be null (nothing stored).</summary>
public sealed record LicenceClockState(DateTime? MarkUtc, DateTime? LastResetIssuedUtc, IReadOnlyList<LicenceRevocation> Revoked,
    WipeHold? Hold = null, IReadOnlyList<CachedLease>? Cached = null, IReadOnlyList<LicenceNoticeMarker>? Notices = null,
    LicenceWipeRecord? Wiped = null)
{
    public static LicenceClockState Empty { get; } = new(null, null, Array.Empty<LicenceRevocation>());
}

/// <summary>
/// INV-L4's pure rules over <see cref="LicenceClockState"/>. Guard: LicenceClockRollbackTests.
/// </summary>
public static class LicenceClockRules
{
    /// <summary>
    /// The stored mark is raised by every observation, UNCAPPED: mark = max(mark, clock). A cap at the validity end
    /// would let a client let the lease end and set the clock back for Full forever (critic C-1, critic/clock_model.py).
    /// </summary>
    public static LicenceClockState Raise(LicenceClockState state, DateTime clockUtc) =>
        state.MarkUtc is { } m && m >= clockUtc ? state : state with { MarkUtc = clockUtc };

    /// <summary>
    /// The reset lease (support's fix for a forward clock glitch): the latest verified ACTIVE lease with
    /// resetClockMark = true, for a licence id in <paramref name="installedLicenseIds"/>, whose issuedUtc is LATER than
    /// the last reset the store has seen, SETS the mark to that issuedUtc. A replayed older (or the same) reset lease
    /// does nothing. Returns whether a reset was applied (the one case the store may lower the mark).
    /// </summary>
    public static (LicenceClockState State, bool Applied) ApplyReset(
        LicenceClockState state, IReadOnlyList<LeaseReadResult> leases, IReadOnlySet<string> installedLicenseIds)
    {
        var reset = (leases ?? Array.Empty<LeaseReadResult>())
            .Where(l => l.Lease is { Status: LeaseStatus.Active, ResetClockMark: true })
            .Select(l => l.Lease!)
            .Where(l => installedLicenseIds.Contains(l.LicenseId))
            .OrderByDescending(l => l.IssuedUtc)
            .FirstOrDefault();
        if (reset is null) return (state, false);
        if (state.LastResetIssuedUtc is { } last && reset.IssuedUtc <= last) return (state, false);
        return (state with { MarkUtc = reset.IssuedUtc, LastResetIssuedUtc = reset.IssuedUtc }, true);
    }

    /// <summary>
    /// INV-L10: the lease cache after a check. Per licence id it keeps ONE entry, the latest verified lease: the cached
    /// one (already re-verified, <paramref name="verifiedCached"/>) is replaced only by a verified FILE lease with a
    /// later issuedUtc for that id, or the same issuedUtc and revoked over active (LeaseGate.Decider's tie rule). Entries
    /// that did not re-verify are not in <paramref name="verifiedCached"/>, so they drop out. Guard: LeaseUnlockTests.
    /// </summary>
    public static IReadOnlyList<CachedLease> UpdateCache(IReadOnlyList<LeaseReadResult> verifiedCached, IReadOnlyList<LeaseReadResult> files)
    {
        var byId = new Dictionary<string, LeaseReadResult>(StringComparer.Ordinal);
        foreach (var c in verifiedCached ?? Array.Empty<LeaseReadResult>())
            if (c.Lease is not null && c.Envelope is not null) byId[c.Lease.LicenseId] = c;
        foreach (var f in files ?? Array.Empty<LeaseReadResult>())
        {
            if (f.Lease is not { } lease || f.Envelope is null) continue;
            if (byId.TryGetValue(lease.LicenseId, out var held) && !Supersedes(lease, held.Lease!)) continue;
            byId[lease.LicenseId] = f;
        }
        return byId.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new CachedLease(kv.Key, kv.Value.Envelope!)).ToList();
    }

    private static bool Supersedes(LeaseFile candidate, LeaseFile held) =>
        candidate.IssuedUtc > held.IssuedUtc
        || (candidate.IssuedUtc == held.IssuedUtc && candidate.Status == LeaseStatus.Revoked && held.Status == LeaseStatus.Active);

    /// <summary>highWater = max(stored mark, every SIGNED time seen: verified lease issuedUtc, verified bundle createdUtc).</summary>
    public static DateTime HighWater(LicenceClockState state, IEnumerable<DateTime> signedTimesUtc)
    {
        var hw = state.MarkUtc ?? DateTime.MinValue;
        foreach (var t in signedTimesUtc ?? Array.Empty<DateTime>())
            if (t > hw) hw = t;
        return hw;
    }
}

/// <summary>
/// INV-L5 (lane licence-leases-and-revocation): the licence clock's store, <see cref="FileName"/> in the directory of
/// the settings file the INSTANCE UserSettingsService names (never the static resolver, which ignores the test
/// override: C-12). DPAPI CurrentUser with its own entropy; written atomically (temp + move); the mark only ever goes UP
/// except through a valid reset. Unreadable or undecryptable = absent (the floor is then the signed times) plus a
/// Warning, never a crash. Guard: LicenceClockStoreTests.
/// </summary>
public sealed class LicenceClockStore
{
    public const string FileName = "licence-clock.dat";

    /// <summary>Its own entropy: a blob from another SQLTriage DPAPI store does not decrypt as this one.</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SQLTriage.LicenceClock.v1");

    private readonly ILogger? _logger;

    public LicenceClockStore(string directory, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _logger = logger;
        FilePath = Path.Combine(directory, FileName);

        // A test host must never bind the real profile's store (RealUserProfileGuard). The settings file is already
        // guarded; this is the same guard at this file's own constructor, because a path derived wrongly here would
        // otherwise write the operator's real licence clock from a test.
        var realDir = Path.GetDirectoryName(UserSettingsService.DefaultSettingsFilePath());
        if (realDir is not null && string.Equals(Path.GetFullPath(directory).TrimEnd('\\', '/'),
                Path.GetFullPath(realDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            RealUserProfileGuard.RefuseRealProfileUnderTest(nameof(LicenceClockStore), FilePath,
                "construct the UserSettingsService with a scratch settings path; the store sits beside it.");
    }

    public string FilePath { get; }

    /// <summary>The stored state, or <see cref="LicenceClockState.Empty"/> when absent or unreadable (Warning).</summary>
    public LicenceClockState Load() => Load(warn: true);

    private LicenceClockState Load(bool warn)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(FilePath)) return LicenceClockState.Empty;
        try
        {
            var wrapped = File.ReadAllBytes(FilePath);
            var json = ProtectedData.Unprotect(wrapped, Entropy, DataProtectionScope.CurrentUser);
            var dto = JsonSerializer.Deserialize<Dto>(json) ?? throw new InvalidDataException("empty store");
            if (dto.V != 1) throw new InvalidDataException("unknown store version " + dto.V);
            return new LicenceClockState(
                Parse(dto.MarkUtc), Parse(dto.LastResetIssuedUtc),
                (dto.Revoked ?? new List<RevokedDto>())
                    .Where(r => !string.IsNullOrWhiteSpace(r.LicenseId) && r.Customer is not null && Parse(r.RevokedIssuedUtc) is not null)
                    .Select(r => new LicenceRevocation(r.LicenseId!, r.Customer!, Parse(r.RevokedIssuedUtc)!.Value))
                    .ToList(),
                string.IsNullOrWhiteSpace(dto.HoldLicenseId) ? null
                    : new WipeHold(dto.HoldLicenseId!, Math.Max(0, dto.HoldAccumulatedSeconds), dto.HoldJumpSeen, dto.HoldAcknowledged,
                        Parse(dto.HoldStartedUtc)),
                (dto.Cached ?? new List<CachedDto>())
                    .Where(c => !string.IsNullOrWhiteSpace(c.LicenseId) && !string.IsNullOrEmpty(c.Envelope))
                    .Select(c => TryBase64(c.Envelope!) is { } bytes ? new CachedLease(c.LicenseId!, bytes) : null)
                    .Where(c => c is not null).Select(c => c!)
                    .ToList(),
                (dto.Notices ?? new List<NoticeDto>())
                    .Where(n => !string.IsNullOrWhiteSpace(n.LicenseId) && Parse(n.KeyUtc) is not null
                                && Enum.GetNames<LicenceNoticePhase>().Contains(n.Phase, StringComparer.Ordinal))
                    .Select(n => new LicenceNoticeMarker(n.LicenseId!, Enum.Parse<LicenceNoticePhase>(n.Phase!), Parse(n.KeyUtc)!.Value))
                    .ToList(),
                ReadWiped(dto.Wiped));
        }
        catch (Exception ex)
        {
            if (warn)
                _logger?.LogWarning(ex,
                    "[LicenceClock] {File} could not be read, so it is treated as absent: the licence clock falls back to "
                    + "the signed times, and any revocation record it held is forgotten.", FilePath);
            return LicenceClockState.Empty;
        }
    }

    /// <summary>
    /// Writes <paramref name="next"/> atomically. Monotonic: unless <paramref name="resetApplied"/>, a mark lower than
    /// the one on disk is NOT written (the disk's is kept). Returns false (and logs a Warning) when the write failed.
    /// </summary>
    public bool Save(LicenceClockState next, bool resetApplied)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (!resetApplied)
            {
                var onDisk = Load(warn: false);
                if (onDisk.MarkUtc is { } disk && (next.MarkUtc is null || next.MarkUtc < disk))
                    next = next with { MarkUtc = disk };
            }

            var dto = new Dto
            {
                V = 1,
                MarkUtc = Format(next.MarkUtc),
                LastResetIssuedUtc = Format(next.LastResetIssuedUtc),
                Revoked = next.Revoked.Select(r => new RevokedDto
                {
                    LicenseId = r.LicenseId, Customer = r.Customer, RevokedIssuedUtc = Format(r.RevokedIssuedUtc),
                }).ToList(),
                HoldLicenseId = next.Hold?.LicenseId,
                HoldAccumulatedSeconds = next.Hold?.AccumulatedSeconds ?? 0,
                HoldJumpSeen = next.Hold?.JumpSeen ?? false,
                HoldAcknowledged = next.Hold?.Acknowledged ?? false,
                HoldStartedUtc = Format(next.Hold?.StartedUtc),
                Cached = (next.Cached ?? Array.Empty<CachedLease>()).Select(c => new CachedDto
                {
                    LicenseId = c.LicenseId, Envelope = Convert.ToBase64String(c.Envelope),
                }).ToList(),
                Notices = (next.Notices ?? Array.Empty<LicenceNoticeMarker>()).Select(n => new NoticeDto
                {
                    LicenseId = n.LicenseId, Phase = n.Phase.ToString(), KeyUtc = Format(n.KeyUtc),
                }).ToList(),
                Wiped = next.Wiped is not { } w ? null : new WipedDto
                {
                    LicenseId = w.LicenseId, Customer = w.Customer,
                    Reason = w.Reason == LicenceWipeReason.Revoked ? "revoked" : "lapsed", AtUtc = Format(w.AtUtc),
                },
            };
            var wrapped = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(dto), Entropy, DataProtectionScope.CurrentUser);

            var dir = Path.GetDirectoryName(FilePath);
            if (dir is not null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            // The WriteAtomic pattern (UserSettingsLicenseExtensions): temp beside the target, then one move.
            var temp = FilePath + ".tmp";
            File.WriteAllBytes(temp, wrapped);
            // K12 (R7): the one shared mover, synchronous and never cancellable; a transient handle on the target is retried
            // (TransientHandleReplaceMoveCensusTests), and a move that still fails is the Warning below, as before.
            SQLTriage.Data.AtomicFileMover.MoveOverTarget(temp, FilePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[LicenceClock] Writing {File} failed; the licence clock keeps its in-memory mark.", FilePath);
            return false;
        }
    }

    /// <summary>
    /// INV (stage 2 C): a licence notice is sent ONCE per (licence id, phase, key), across restarts. Returns true only
    /// for the call that ADDED the marker and wrote it (atomically, through <see cref="Save"/>); an existing marker, or
    /// a write that failed, is false, so a store that cannot be written never sends the same notice every tick. The
    /// caller serialises calls with the store's other writers (LicenseService takes its unlock gate). Guard:
    /// LicenceNoticeTests.
    /// </summary>
    public bool TryClaimNotice(string licenseId, LicenceNoticePhase phase, DateTime keyUtc)
    {
        if (string.IsNullOrWhiteSpace(licenseId)) return false;
        var state = Load();
        var markers = state.Notices ?? Array.Empty<LicenceNoticeMarker>();
        var key = DateTime.SpecifyKind(keyUtc, DateTimeKind.Utc);
        if (markers.Any(m => m.Phase == phase && m.KeyUtc == key && string.Equals(m.LicenseId, licenseId, StringComparison.Ordinal)))
            return false;
        return Save(state with { Notices = markers.Append(new LicenceNoticeMarker(licenseId, phase, key)).ToList() },
            resetApplied: false);
    }

    /// <summary>INV-L12: the wipe record, or null when absent or malformed (a blank customer, an unknown reason, no time).</summary>
    private static LicenceWipeRecord? ReadWiped(WipedDto? w)
    {
        if (w is null || string.IsNullOrWhiteSpace(w.Customer) || Parse(w.AtUtc) is not { } at) return null;
        LicenceWipeReason reason;
        if (string.Equals(w.Reason, "revoked", StringComparison.Ordinal)) reason = LicenceWipeReason.Revoked;
        else if (string.Equals(w.Reason, "lapsed", StringComparison.Ordinal)) reason = LicenceWipeReason.Lapsed;
        else return null;
        return new LicenceWipeRecord(string.IsNullOrWhiteSpace(w.LicenseId) ? null : w.LicenseId, w.Customer!, reason, at);
    }

    private static byte[]? TryBase64(string s)
    {
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { return null; }
    }

    private static string? Format(DateTime? utc) =>
        utc?.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime? Parse(string? iso)
    {
        var d = ManifestDate.Read(iso);
        return d.Kind == ManifestDateKind.Parsed ? DateTime.SpecifyKind(d.Utc!.Value, DateTimeKind.Utc) : null;
    }

    private sealed class Dto
    {
        [JsonPropertyName("v")] public int V { get; set; }
        [JsonPropertyName("markUtc")] public string? MarkUtc { get; set; }
        [JsonPropertyName("lastResetIssuedUtc")] public string? LastResetIssuedUtc { get; set; }
        [JsonPropertyName("revoked")] public List<RevokedDto>? Revoked { get; set; }
        [JsonPropertyName("holdLicenseId")] public string? HoldLicenseId { get; set; }
        [JsonPropertyName("holdAccumulatedSeconds")] public double HoldAccumulatedSeconds { get; set; }
        [JsonPropertyName("holdJumpSeen")] public bool HoldJumpSeen { get; set; }
        [JsonPropertyName("holdAcknowledged")] public bool HoldAcknowledged { get; set; }
        [JsonPropertyName("holdStartedUtc")] public string? HoldStartedUtc { get; set; }
        [JsonPropertyName("cached")] public List<CachedDto>? Cached { get; set; }
        [JsonPropertyName("notices")] public List<NoticeDto>? Notices { get; set; }
        [JsonPropertyName("wiped")] public WipedDto? Wiped { get; set; }
    }

    private sealed class WipedDto
    {
        [JsonPropertyName("licenseId")] public string? LicenseId { get; set; }
        [JsonPropertyName("customer")] public string? Customer { get; set; }
        [JsonPropertyName("reason")] public string? Reason { get; set; }
        [JsonPropertyName("atUtc")] public string? AtUtc { get; set; }
    }

    private sealed class CachedDto
    {
        [JsonPropertyName("licenseId")] public string? LicenseId { get; set; }
        [JsonPropertyName("envelope")] public string? Envelope { get; set; }
    }

    private sealed class NoticeDto
    {
        [JsonPropertyName("licenseId")] public string? LicenseId { get; set; }
        [JsonPropertyName("phase")] public string? Phase { get; set; }
        [JsonPropertyName("keyUtc")] public string? KeyUtc { get; set; }
    }

    private sealed class RevokedDto
    {
        [JsonPropertyName("licenseId")] public string? LicenseId { get; set; }
        [JsonPropertyName("customer")] public string? Customer { get; set; }
        [JsonPropertyName("revokedIssuedUtc")] public string? RevokedIssuedUtc { get; set; }
    }
}
