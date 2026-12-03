/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Shared formula-neutralising CSV cell helper (INV-4, member m4) for page and service CSV writers.
    /// Neutralises cells starting with <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, <c>\t</c>, or <c>\r</c>
    /// (except numeric signed values matching <see cref="SignedNumberStyle"/> in invariant culture) and
    /// quotes cells containing commas, quotes, CR, or LF (or always when <c>alwaysQuote</c> is true).
    /// <para>INVARIANT (K1, lane antigravity-waves-1-7-land): in every CSV a person opens in Excel, each value
    /// the code appends is a <see cref="Cell"/> or a <see cref="Number"/> call. <see cref="Number"/> is the ONLY
    /// path for a number the code formats: it formats with the invariant culture, so the signed-number exemption in
    /// <see cref="GuardFormula"/> never has to guess which culture wrote a string. Machine-read CSVs keep their
    /// A cell whose value is an OBJECT (a DataRow value, a reader.GetValue value) goes through <see cref="Value"/>,
    /// which sends a number to <see cref="Number"/> and everything else to <see cref="Cell"/> (K1-G03).
    /// The census that enumerates the writers from the syntax trees is <c>PageCsvCellCensusTests</c>.</para>
    /// </summary>
    // PageCsv guard: PageCsvCellCensusTests
    internal static class PageCsv
    {
        private static readonly char[] QuoteChars = { ',', '"', '\r', '\n' };

        private const NumberStyles SignedNumberStyle =
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

        internal static string GuardFormula(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            var first = value[0];
            if (first is '=' or '+' or '-' or '@' or '\t' or '\r')
            {
                // The exemption is for a FINITE signed number only (K1-G04): "-Infinity", "+NaN" and "+1e400" parse
                // too, and Excel reads "-Infinity" as a formula (#NAME?), so they take the prefix like any other text.
                if ((first is '+' or '-')
                    && double.TryParse(value, SignedNumberStyle, CultureInfo.InvariantCulture, out var parsed)
                    && double.IsFinite(parsed))
                {
                    return value;
                }
                return "'" + value;
            }
            return value;
        }

        internal static string Cell(string? value, bool alwaysQuote = false)
        {
            if (string.IsNullOrEmpty(value))
                return alwaysQuote ? "\"\"" : string.Empty;

            var safe = GuardFormula(value);
            if (alwaysQuote || safe.IndexOfAny(QuoteChars) >= 0)
                return "\"" + safe.Replace("\"", "\"\"") + "\"";

            return safe;
        }

        /// <summary>What <see cref="Number"/> says when it is handed something that is not a number. CONSTANT words
        /// (A1-G07): the type that was passed is in the exception's Data, under <see cref="RefusedValueTypeKey"/>.</summary>
        internal const string NumberTakesANumberOnly =
            "PageCsv.Number takes a numeric value only (sbyte, byte, short, ushort, int, uint, long, ulong, decimal, "
            + "float, double). Anything else is text for a CSV: use PageCsv.Cell(value.ToString()).";

        /// <summary>The <c>Exception.Data</c> key under which <see cref="Number"/> names the type it refused.</summary>
        internal const string RefusedValueTypeKey = "PageCsv.RefusedValueType";

        /// <summary>
        /// A numeric cell: <paramref name="value"/> formatted with the invariant culture (so <c>-0.5</c> stays
        /// <c>-0.5</c> under de-DE and Excel reads a number). Null gives an empty cell. The text is quoted only
        /// when the format itself put a comma or a quote in it (a grouped format such as <c>N0</c> above 999),
        /// so a number can never split its row. No formula prefix is added: the text comes from a number, not
        /// from data. Text cells go through <see cref="Cell"/>.
        /// <para>It takes the eleven numeric types ONLY (K1-G05): a TimeSpan, DateTime, Guid or enum is IFormattable
        /// too, would be written with no guard (<c>-00:00:05</c> starts with a minus), and belongs in
        /// <see cref="Cell"/>; passing one throws. A value that is not finite (NaN, an infinity) gives an EMPTY
        /// cell (K1-G04): Excel reads <c>-Infinity</c> as a formula, and an empty cell says "no number".</para>
        /// </summary>
        internal static string Number(IFormattable? value, string? format = null)
        {
            if (value is null) return string.Empty;
            if (!IsNumber(value))
            {
                // The words are CONSTANT (A1-G07; ComposedProductThrowCensusTests lists this throw by them); the type
                // that was passed goes in Data, for the log.
                var refused = new ArgumentException(NumberTakesANumberOnly, nameof(value));
                refused.Data[RefusedValueTypeKey] = value.GetType().Name;
                throw refused;
            }
            if (value is double d && !double.IsFinite(d)) return string.Empty;
            if (value is float f && !float.IsFinite(f)) return string.Empty;

            var text = value.ToString(format, CultureInfo.InvariantCulture);
            if (text.IndexOfAny(QuoteChars) >= 0)
                return "\"" + text.Replace("\"", "\"\"") + "\"";
            return text;
        }

        private static bool IsNumber(object value) =>
            value is sbyte or byte or short or ushort or int or uint or long or ulong or decimal or float or double;

        /// <summary>
        /// An OBJECT cell, by its runtime type (K1-G03): null or DBNull gives the empty cell; one of the eleven
        /// numeric types goes to <see cref="Number"/> (invariant text, so a boxed <c>-0.5</c> is <c>-0.5</c> under a
        /// decimal-comma culture and never the text <c>'-0,5</c>), wrapped in quotes when
        /// <paramref name="alwaysQuote"/>; a string goes to <see cref="Cell"/>; anything else (DateTime, bool, Guid,
        /// byte[]) goes to <c>Cell(value.ToString())</c>, as it was written before this method existed.
        /// Call sites: Pages/DbaTools.razor ExportCsv, Pages/FullAudit.razor AutoExportAuditResults.
        /// </summary>
        internal static string Value(object? value, bool alwaysQuote = false)
        {
            if (value is null || value is DBNull) return Cell(null, alwaysQuote);
            if (value is string s) return Cell(s, alwaysQuote);
            if (IsNumber(value))
            {
                var number = Number((IFormattable)value);
                return alwaysQuote ? "\"" + number + "\"" : number;
            }
            return Cell(value.ToString(), alwaysQuote);
        }
    }
}
