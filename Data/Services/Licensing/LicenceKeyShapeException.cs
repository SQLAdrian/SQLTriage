/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>
/// The licence key typed into the card is neither a 24-word phrase nor a Base-64 key (LicenseService.DecodeKeyInput).
///
/// <para><b>INV-AUTH (lane handled-exception-text-in-results-and-api, build round 2, 2026-10-27).</b> Until this round
/// the refusal was a <see cref="FormatException"/> carrying this sentence, and TryActivate composed it into the house
/// sentence, so the operator lost the one thing it says: which two shapes are accepted. It is now an app-owned type
/// registered in <see cref="SafeErrorText.AuthoredRefusals"/>. Its only constructor takes no string: the message is
/// literals and one integer (the WORD COUNT of what was pasted, never a word of it), so it can carry no pasted text and
/// no driver text. <c>AuthoredRefusalCensusTests</c> sees every construction; <c>LicenceCardHardeningTests</c>
/// (ANonPhraseNonBase64KeyNamesBothAcceptedForms) pins the sentence through TryActivate.</para>
/// </summary>
public sealed class LicenceKeyShapeException : FormatException
{
    /// <param name="wordCount">How many whitespace-separated words the pasted key carried.</param>
    public LicenceKeyShapeException(int wordCount) : base(Describe(wordCount)) { }

    /// <summary>The sentence: literals and the count only.</summary>
    internal static string Describe(int wordCount)
        => "that is not a 24-word phrase and not a Base-64 key. What you pasted carries "
           + wordCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + (wordCount == 1 ? "word" : "words")
           + ". A licence phrase is exactly 24 words. Paste it from your licence email, whole.";
}
