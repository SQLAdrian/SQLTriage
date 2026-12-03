/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Globalization;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Times from a UTC clock that are shown to a person go through here, so the text says it is UTC
    /// (SMALL-D1 = A, lane small-followups-0924; the precedent is every shipped notification template's
    /// "Time (UTC)" label and ServerConfiguration.razor's gate finding F7, "UTC is stated, never implied").
    ///
    /// <para>The CALLERS ARE NOT CENSUSED: there is no syntax-tree census (the test project references
    /// only ScriptDom), and 41 HH-format sites are untraced (item 1 tripwire, lane small-followups-0924).
    /// A new call site is found by review, not by a test. Behaviour is pinned by <c>TimeTextTests</c>.</para>
    /// </summary>
    internal static class TimeText
    {
        /// <summary>
        /// Formats <paramref name="t"/> with the invariant culture and appends " UTC". A value of Kind
        /// Local is converted to UTC first. Kind Utc and Kind Unspecified are formatted as they are:
        /// every caller passes a value taken from a UTC clock, and Unspecified is what a parse of a
        /// stored UTC string without a zone gives back.
        /// </summary>
        internal static string Utc(DateTime t, string format)
        {
            var utc = t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t;
            return utc.ToString(format, CultureInfo.InvariantCulture) + " UTC";
        }
    }
}
