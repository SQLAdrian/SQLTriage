/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using SQLTriage.Data.Services.Licensing.Crypto;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>What the key-file pickup's read-only probe made of one bundle (lane bundle-licence-hardening M1).</summary>
public enum BundleProbeOutcome
{
    /// <summary>The bundle verified and the key opened it.</summary>
    Opened,

    /// <summary>The bundle was read, its signature verified, and no AAD candidate decrypted it: the KEY failed.
    /// The only outcome that renames the key file.</summary>
    KeyDidNotOpen,

    /// <summary>The verifier refused the bundle (see the refusal kind). The key was never tried.</summary>
    Refused,

    /// <summary>The bundle file could not be read off disk. The key was never tried.</summary>
    Unreadable,

    /// <summary>The bundle verified, but its signed contents are not a readable licence bundle.</summary>
    FormatError,
}

/// <summary>
/// THE ONE MAPPING from "why a bundle was not used" to the words a person reads (lane bundle-licence-hardening M1,
/// rulings C-03, C-04, C-07). Install, key-file pickup, the Full unlock scan, its summary and failure reason, the free
/// bundle load and the free-bundle release check all word their refusals through here, so the card, the log and the
/// CLI cannot drift apart.
///
/// <para>INVARIANT: every <see cref="BundleEnvelopeRefusal"/> other than None, and every
/// <see cref="BundleProbeOutcome"/> other than Opened, has its own sentence. Guarded STRUCTURALLY by
/// BundleRefusalWordingTests.Every_refusal_kind_has_wording and Every_probe_outcome_has_wording (Enum.GetValues), and
/// every product member that calls BundleEnvelope.TryOpenVerified also calls <see cref="Because"/>
/// (BundleRefusalWordingTests.Every_verifier_caller_words_through_the_mapping, IL via ProductIl).</para>
/// </summary>
public static class BundleRefusalWording
{
    /// <summary>The reason, as a clause that follows "because". None is a caller bug and throws.</summary>
    public static string Because(BundleEnvelopeRefusal why) => why switch
    {
        BundleEnvelopeRefusal.Unsigned => "it is not signed by SQLDBA, so it is an older copy or not a licence bundle at all",
        BundleEnvelopeRefusal.BadSignature => "its signature does not check out, which means the file was damaged or changed after it was signed",
        // C-07: true today (one production key) and still true after a key rotation, when an older app meets a
        // bundle signed by the newer key.
        BundleEnvelopeRefusal.UnknownKey => "it is signed by a key this version of SQLTriage does not know",
        BundleEnvelopeRefusal.Malformed => "the file is empty, truncated or not a SQLTriage licence bundle",
        BundleEnvelopeRefusal.KindNotAllowed => "it is not the kind of bundle expected here",
        _ => throw new ArgumentOutOfRangeException(nameof(why), why, "no wording for this refusal"),
    };

    /// <summary>What the reader can do about it, as a whole sentence.</summary>
    public static string Remedy(BundleEnvelopeRefusal why) => why switch
    {
        BundleEnvelopeRefusal.Malformed or BundleEnvelopeRefusal.BadSignature =>
            "Copy the bundle you were sent again. If it is still refused, ask for a re-issued licence bundle.",
        BundleEnvelopeRefusal.UnknownKey => "Ask for a re-issued licence bundle, or update SQLTriage.",
        BundleEnvelopeRefusal.None => throw new ArgumentOutOfRangeException(nameof(why), why, "no wording for this refusal"),
        _ => "Ask for a re-issued licence bundle.",
    };

    /// <summary>The reason for one probe outcome. Refused defers to <see cref="Because"/> with its kind.</summary>
    public static string ProbeBecause(BundleProbeOutcome outcome, BundleEnvelopeRefusal refusal) => outcome switch
    {
        BundleProbeOutcome.Refused => Because(refusal),
        BundleProbeOutcome.Unreadable => "the bundle file could not be read off disk",
        BundleProbeOutcome.FormatError => "its signature checks out and its contents are not a readable licence bundle",
        BundleProbeOutcome.KeyDidNotOpen => "the key did not open it",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "no wording for this probe outcome"),
    };

    /// <summary>The remedy for one probe outcome that is the BUNDLE's fault (never KeyDidNotOpen or Opened).</summary>
    public static string ProbeRemedy(BundleProbeOutcome outcome, BundleEnvelopeRefusal refusal) => outcome switch
    {
        BundleProbeOutcome.Refused => Remedy(refusal),
        BundleProbeOutcome.Unreadable => "Check that the file is not open in another program, then restart SQLTriage.",
        BundleProbeOutcome.FormatError => "Ask for a re-issued licence bundle.",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "this outcome is the key's, not the bundle's"),
    };
}
