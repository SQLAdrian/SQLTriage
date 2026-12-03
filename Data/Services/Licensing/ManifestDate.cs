/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>
/// INV-8b (lane service-first-u8, ruled 2026-09-28). ONE reader for every manifest date. ABSENT = perpetual
/// (legacy bundles predate the expiry fields: ruled); PRESENT but unreadable = <see cref="ManifestDateKind.Unreadable"/>,
/// which every expiry caller treats as EXPIRED (fail closed). Census:
/// ManifestExpiryReadCensusTests.Every_expiry_field_is_read_through_ManifestDate (and the behaviour, ManifestExpiryFailClosedTests).
/// </summary>
public readonly record struct ManifestDate(ManifestDateKind Kind, DateTime? Utc)
{
    /// <summary>ISO-8601 UTC (trailing Z), InvariantCulture, AdjustToUniversal | AssumeUniversal: the rules the two
    /// private parsers it replaces used.</summary>
    public static ManifestDate Read(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return new ManifestDate(ManifestDateKind.Absent, null);
        return DateTime.TryParse(iso, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
            ? new ManifestDate(ManifestDateKind.Parsed, dt)
            : new ManifestDate(ManifestDateKind.Unreadable, null);
    }

    /// <summary>Unreadable is expired; Absent never is; Parsed is expired from its instant on.</summary>
    public bool IsExpiredAt(DateTime nowUtc) =>
        Kind == ManifestDateKind.Unreadable || (Kind == ManifestDateKind.Parsed && nowUtc >= Utc!.Value);
}

public enum ManifestDateKind { Absent, Parsed, Unreadable }
