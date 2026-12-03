/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SQLTriage.Data.Services.Editions;

/// <summary>
/// Parser for Config/paid-config-files.txt: one entry per line, "&lt;file name&gt; &lt;ContentKind member
/// name&gt;"; blank lines and lines starting with '#' are ignored. Names are prefixed "Config/".
/// Throws on an unknown or comma-joined member, a duplicate name, a malformed line or zero entries: a paid list that
/// parses to nothing would silently ungate every paid file. Census: PaidConfigListParseTests.
/// </summary>
public static class PaidConfigList
{
    public static IReadOnlyDictionary<string, ContentKind> Parse(Stream s)
    {
        if (s is null) throw new ArgumentNullException(nameof(s));
        var result = new Dictionary<string, ContentKind>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? line;
        int lineNo = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNo++;
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
                throw new FormatException(
                    $"Paid config list line {lineNo}: expected '<file name> <ContentKind>', got '{trimmed}'.");

            if (parts[1].Contains(',')   // Enum.TryParse would OR comma-joined names into another member
                || !Enum.TryParse<ContentKind>(parts[1], ignoreCase: false, out var kind)
                || !Enum.IsDefined(typeof(ContentKind), kind)
                || int.TryParse(parts[1], out _))
                throw new FormatException($"Paid config list line {lineNo}: unknown content kind '{parts[1]}'.");

            var path = "Config/" + parts[0];
            if (!result.TryAdd(path, kind))
                throw new FormatException($"Paid config list line {lineNo}: duplicate file name '{parts[0]}'.");
        }

        if (result.Count == 0)
            throw new FormatException("Paid config list has no entries.");
        return result;
    }
}
