/* In the name of God, the Merciful, the Compassionate */

using System;

namespace SQLTriage.Tests;

/// <summary>
/// Exempts a test type that reads the PRODUCT assembly's IL or PE metadata from the build-configuration guard, with
/// the reason. Read by <see cref="ProductCountGuardCensusTests"/> through <see cref="CensusMarkers"/>; the mark lives on
/// the type, so a renamed or moved type carries its exemption and no distant list can go stale.
///
/// <para><b>THE ONLY ADMISSIBLE REASON</b> is that the type pins no number (it asserts sets, presences or emptinesses):
/// <c>ProductCountGuardCensusTests.The_exemption_list_holds_only_types_that_pin_no_number</c> checks that premise
/// from structure and goes red the day a marked type pins one. Put the mark on the OUTERMOST class: the reach analyser
/// folds every nested and compiler-generated type into it, so a mark on a nested type is red.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PinsNoProductNumberAttribute : Attribute
{
    public PinsNoProductNumberAttribute(string why) => Why = why;

    /// <summary>Why the type pins no number. Required and non-empty (the census reds an empty one).</summary>
    public string Why { get; }
}
