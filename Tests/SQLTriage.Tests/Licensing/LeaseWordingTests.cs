/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>INV-L8 (lane licence-leases-and-revocation): every lease sentence, from LeaseWording only.</summary>
public sealed class LeaseWordingTests
{
    private static readonly DateTime E = new(2027, 4, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime S = new(2027, 4, 8, 0, 0, 0, DateTimeKind.Utc);

    private static IEnumerable<string> All() => new[]
    {
        LeaseWording.EndingSoon(E, S), LeaseWording.Revoked, LeaseWording.ClockBehind(E), LeaseWording.ClockJumpHold,
        LeaseWording.LapseHold, LeaseWording.NoLease, LeaseWording.WrongLicence, LeaseWording.Invalid, LeaseWording.LeaseEnds(E),
        LeaseWording.LicenceIncomplete, LeaseWording.BundleNoLease, LeaseWording.BundleWithdrawn, LeaseWording.AlertTitleEnding,
        LeaseWording.AlertTitleHold, LeaseWording.AlertTitleKeyRemoved,
    };

    [Fact]
    public void Adrians_texts_are_exact()
    {
        Assert.Equal("Your SQLTriage licence has expired, or SQLDBA has withdrawn this SQLTriage licence. SQLTriage is running "
            + "in Community mode, and the saved licence key has been removed from this PC. Contact SQLDBA if you think this "
            + "is a mistake.", LeaseWording.Revoked);
        Assert.Equal("Your SQLTriage licence lease ends on 2027-04-01. Ask SQLDBA for a renewed lease file and place it beside "
            + "SQLTriage.exe. Without it, on 2027-04-08 SQLTriage returns to Community mode and removes the saved licence key "
            + "from this PC.", LeaseWording.EndingSoon(E, S));
        Assert.Equal("This PC's clock is earlier than the last time SQLTriage saw (2027-04-01). SQLTriage judges the licence "
            + "by that date until the clock is corrected.", LeaseWording.ClockBehind(E));
        Assert.Equal("This PC's clock seems to have leapt forward by some mystical means, past the end of your SQLTriage "
            + "licence lease. SQLTriage is running in Community mode. If the time is wrong, ask SQLDBA for a reset lease file "
            + "and place it beside SQLTriage.exe within 24 hours, or the saved licence key will be removed from this PC.",
            LeaseWording.ClockJumpHold);
        Assert.Equal("Your SQLTriage licence lease has ended. SQLTriage is running in Community mode. Place a renewed lease "
            + "file beside SQLTriage.exe within 24 hours, or the saved licence key will be removed from this PC.",
            LeaseWording.LapseHold);
    }

    /// <summary>Fix brief v3: the sentences MOVED here from the card and the alert engine, and the narrowed Invalid's new
    /// sibling, each pinned, and each consumer reading this class's member rather than its own copy.</summary>
    [Fact]
    public void The_moved_and_new_texts_are_exact_and_read_from_here()
    {
        Assert.Equal("This SQLTriage licence is missing information SQLTriage needs. SQLTriage is running in Community mode. "
            + "Contact SQLDBA for a replacement licence.", LeaseWording.LicenceIncomplete);
        Assert.Equal("opened, no current lease for it, not used", LeaseWording.BundleNoLease);
        Assert.Equal("opened, its licence is withdrawn, not used", LeaseWording.BundleWithdrawn);
        Assert.Equal("SQLTriage licence lease ending", LeaseWording.AlertTitleEnding);
        Assert.Equal("SQLTriage licence stopped: key removal pending", LeaseWording.AlertTitleHold);
        Assert.Equal("SQLTriage licence key removed", LeaseWording.AlertTitleKeyRemoved);

        Assert.Equal(LeaseWording.AlertTitleEnding, SQLTriage.Data.Services.AlertEvaluationService.LicenceEndingTitle);
        Assert.Equal(LeaseWording.AlertTitleHold, SQLTriage.Data.Services.AlertEvaluationService.LicenceHoldTitle);
        Assert.Equal(LeaseWording.AlertTitleKeyRemoved, SQLTriage.Data.Services.AlertEvaluationService.LicenceKeyRemovedTitle);

        // The card's two labels live here only: its source names the members and carries no copy of the text. A
        // character scan of the .razor (a tripwire, not a parse: the render tests are the behaviour guard).
        var card = File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Shared", "ActivateFullAuditCard.razor"));
        Assert.Contains("LeaseWording.BundleNoLease", card);
        Assert.Contains("LeaseWording.BundleWithdrawn", card);
        Assert.DoesNotContain(LeaseWording.BundleNoLease, card);
        Assert.DoesNotContain(LeaseWording.BundleWithdrawn, card);
    }

    private static string RepoRoot() => SQLTriage.Tests.RawPassedScan.RepoRoot().FullName;

    [Fact]
    public void Every_sentence_uses_UK_spelling_and_the_voice_bar()
    {
        foreach (var s in All())
        {
            Assert.DoesNotContain("license", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("—", s);
            Assert.DoesNotContain(" but ", s, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(s));
        }
    }

    [Fact]
    public void Only_the_wipe_states_say_the_key_was_removed()
    {
        Assert.Contains("has been removed", LeaseWording.Revoked);
        foreach (var s in new[] { LeaseWording.EndingSoon(E, S), LeaseWording.ClockBehind(E), LeaseWording.ClockJumpHold,
                                  LeaseWording.LapseHold, LeaseWording.NoLease, LeaseWording.WrongLicence, LeaseWording.Invalid,
                                  LeaseWording.LicenceIncomplete })
            Assert.DoesNotContain("has been removed", s);
    }
}
