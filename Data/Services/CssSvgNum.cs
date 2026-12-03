/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Globalization;

namespace SQLTriage.Data.Services;

/// <summary>
/// THE ONE formatter for a number a browser reads as CSS or SVG (a percentage width, an offset, a coordinate).
/// INVARIANT (K2, lane antigravity-waves-1-7-land, ruling R3): every number in a <c>style</c> or SVG attribute goes
/// through <see cref="F"/>, so a decimal-comma culture, a culture whose minus sign is U+2212, a NaN and a "-0" can
/// never reach the markup. The census that enumerates the attributes from the Razor-generated C# is
/// <c>CssSvgInvariantCultureTests</c>; what this method writes is proved by <c>CssSvgNumTests</c>.
/// </summary>
internal static class CssSvgNum
{
    // CssSvgNum guard: CssSvgInvariantCultureTests
    /// <summary>
    /// <paramref name="value"/> as invariant text. NaN and both infinities give <c>0</c> (a browser drops the
    /// whole declaration on "NaN"). The value is rounded to the decimals <paramref name="format"/> shows, with
    /// Math.Round (to even, as the four Live* copies this replaced did), and a result equal to zero never carries a
    /// minus sign: <c>F(-0.001)</c> is <c>0</c>.
    /// </summary>
    internal static string F(double value, string format = "0.##")
    {
        if (!double.IsFinite(value)) return "0";

        var decimals = DecimalsOf(format);
        var rounded = decimals >= 0 ? Math.Round(value, decimals) : value;
        var text = rounded.ToString(format, CultureInfo.InvariantCulture);
        return IsNegativeZero(text) ? text.Substring(1) : text;
    }

    /// <summary>The decimals a format shows: <c>F1</c> and <c>N1</c> give 1, <c>0.##</c> gives 2, <c>0</c> gives 0.
    /// -1 (no rounding before formatting) for any format this cannot read, such as <c>G</c>, <c>E2</c> or <c>0.0%</c>.</summary>
    private static int DecimalsOf(string? format)
    {
        if (string.IsNullOrEmpty(format) || format.Length > 20) return -1;

        if (char.IsLetter(format[0]))
        {
            if (format[0] is not ('F' or 'f' or 'N' or 'n')) return -1;
            if (format.Length == 1) return 2;
            if (format.Length > 3) return -1;
            var digits = 0;
            for (var i = 1; i < format.Length; i++)
            {
                if (format[i] < '0' || format[i] > '9') return -1;
                digits = digits * 10 + (format[i] - '0');
            }
            return Math.Min(15, digits);
        }

        var afterPoint = -1;
        foreach (var c in format)
        {
            if (c == '.') { if (afterPoint >= 0) return -1; afterPoint = 0; }
            else if (c is '0' or '#') { if (afterPoint >= 0) afterPoint++; }
            else if (c != ',') return -1;
        }
        return afterPoint < 0 ? 0 : Math.Min(15, afterPoint);
    }

    private static bool IsNegativeZero(string text)
    {
        if (text.Length < 2 || text[0] != '-') return false;
        for (var i = 1; i < text.Length; i++)
            if (text[i] is not ('0' or '.' or ',')) return false;
        return true;
    }
}
