/* In the name of God, the Merciful, the Compassionate */
/*
 * SqlSafeIdentifier: THE charset of a SQL identifier SQLTriage is willing to emit or keep: letters, digits, underscore,
 * space, $, # and @ only, 1 to 128 characters. Deliberately conservative: it rejects '.', '[', ']', a quote, ';', '-'
 * and every non-ASCII letter, which is exactly what stops a crafted name from breaking out of brackets. \A ... \z (not
 * ^ ... $): in .NET, $ also matches BEFORE a trailing newline, so ^...$ would accept "Orders\n".
 *
 * Compiled in BOTH editions (lane missing-index-dmv-snapshots-survive-restart, design D2): the missing-index reader
 * (MissingIndexSnapshotReader) filters with it in community and full, and the fix engine's renderers
 * (RemediationOpRenderer, BackupCheckDbOpRenderer, full only) call it, so there is one regex, not two copies.
 * It matches the value AS GIVEN (null reads as empty; no trim); the renderers trim before they call it.
 */

using System.Text.RegularExpressions;

namespace SQLTriage.Data.Services
{
    internal static class SqlSafeIdentifier
    {
        private static readonly Regex Pattern =
            new(@"\A[A-Za-z0-9_@$# ]{1,128}\z", RegexOptions.Compiled);

        /// <summary>True when <paramref name="value"/>, as given, is a safe SQL identifier (null reads as empty: false).</summary>
        public static bool IsMatch(string? value) => Pattern.IsMatch(value ?? string.Empty);
    }
}
