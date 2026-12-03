/* In the name of God, the Merciful, the Compassionate */

using System.Text.RegularExpressions;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Splits a T-SQL script on lines that are just GO (the batch separator), keeping statement
    /// text intact. Anchored to the whole line: a bare substring split on "\nGO" also cuts a
    /// line-leading <c>GOTO Label</c> in half, which the SQLWATCH deploy scripts contain.
    ///
    /// The trailing \r? is essential: the scripts ship CRLF, and in .NET multiline mode $ matches
    /// *before* the \n — so without consuming the \r, "GO\r\n" never matches and GO leaks into the
    /// batch ("Incorrect syntax near 'GO'" / "CREATE/ALTER PROCEDURE must be the first statement").
    ///
    /// <para><b>INVARIANT (INV-8p, lane service-first-u8-stage2, 2026-10-10): this is the ONE GO splitter
    /// for SENDING.</b> Every path that splits a script into batches to send to a server calls
    /// <see cref="Split"/>: the Full Diagnostics runner, the Ola install renderer, the Best Practice and
    /// Ola batch builders and the server-configuration services. Moved here verbatim from
    /// ServerConfigScriptService.cs (full-only) so the community runner can call it too. Guards:
    /// <c>SqlGoBatchSplitterTests.There_is_one_GO_splitter</c> (a TRIPWIRE over string literals in the
    /// product IL; DangerousExecGuard's two GO regexes are allowed because they inspect, they do not
    /// split for sending) and <c>SqlGoBatchSplitterParityTests.Shipped_scripts_split_identically</c>.</para>
    /// </summary>
    public static class SqlGoBatchSplitter
    {
        private static readonly Regex GoLine =
            new(@"^[ \t]*GO[ \t]*(?:--.*)?\r?$",
                RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

        public static string[] Split(string sql) => GoLine.Split(sql);
    }
}
