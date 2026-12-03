/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Globalization;

namespace SQLTriage.Data.Services;

/// <summary>
/// INV-1: Every user-visible file name that carries a UTC time of day gets that stamp from this
/// shared helper, which appends <c>Z</c> under <see cref="CultureInfo.InvariantCulture"/>.
/// </summary>
public static class FileNameStamp
{
    public static string Utc(DateTime utc, string format)
        => utc.ToString(format + "'Z'", CultureInfo.InvariantCulture);
}
