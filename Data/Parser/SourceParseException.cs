/* In the name of God, the Merciful, the Compassionate */

using System;
using SQLTriage.Data.Services;

namespace SQLTriage.Data.Parser
{
    /// <summary>
    /// Thrown by any B2 parser component on fail-fast invariant violation.
    ///
    /// <para><b>INV-AUTH (lane handled-exception-text-in-results-and-api, build round 2, 2026-10-27).</b> The message is
    /// the RULE that refused the check, authored constant text ("check_id collision, already seen in another file"), and
    /// it reaches every caller unchanged (a skipped check's reason, the corpus LoadError banner): this type is registered
    /// in <see cref="SafeErrorText.AuthoredRefusals"/>, and <c>AuthoredRefusalCensusTests</c> goes red when any
    /// construction passes non-constant text. The FILE, the check id and anything read from the file go in
    /// <see cref="AuthoredRefusalException.LogDetail"/>, which only the log sees. Until this round the message began
    /// with the file path, so a LAN caller could not be shown the reason at all.</para>
    /// </summary>
    public sealed class SourceParseException : AuthoredRefusalException
    {
        /// <param name="rule">CONSTANT text: the invariant the check broke.</param>
        public SourceParseException(string rule, Exception? inner = null) : base(rule, inner) { }
    }
}
