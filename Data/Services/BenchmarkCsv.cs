/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Text;

namespace SQLTriage.Data.Services;

/// <summary>
/// INV-2 (lane benchmark-csv-drops-backslash): builds the Benchmark comparison CSV export
/// following RFC 4180.
/// <para>
/// Every field is escaped cleanly so server names like MSI\OLD2017 are not
/// mangled by string template literals, fields with quotes, commas, or newlines are quoted,
/// and internal quotes are doubled.
/// </para>
/// </summary>
public static class BenchmarkCsv
{
    public sealed record BenchmarkCsvRow(
        string MetricLabel,
        string Unit,
        IReadOnlyDictionary<string, double> Values);

    /// <summary>
    /// Builds the RFC 4180 CSV representation of benchmark comparison data.
    /// Header: Metric,"server1","server2",...
    /// Rows: "MetricLabel (Unit)",val1,val2,...
    /// </summary>
    public static string Build(
        IReadOnlyList<string> servers,
        IEnumerable<BenchmarkCsvRow> rows)
    {
        var sb = new StringBuilder();

        // Header: Metric,"server1","server2"...
        sb.Append("Metric");
        foreach (var server in servers)
        {
            sb.Append(',');
            sb.Append(EscapeStringField(server));
        }
        sb.Append("\r\n");

        foreach (var row in rows)
        {
            var labelWithUnit = string.IsNullOrEmpty(row.Unit)
                ? row.MetricLabel
                : $"{row.MetricLabel} ({row.Unit})";
            sb.Append(EscapeStringField(labelWithUnit));

            foreach (var server in servers)
            {
                sb.Append(',');
                double val = 0.0;
                if (row.Values != null && row.Values.TryGetValue(server, out var v))
                {
                    val = v;
                }
                sb.Append(PageCsv.Number(val, "F2"));
            }
            sb.Append("\r\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// RFC 4180 field escaping: wraps in quotes and doubles any contained quotes.
    /// Always wraps in quotes for string fields to guarantee server names and labels stay a single field.
    /// </summary>
    internal static string EscapeStringField(string? value) =>
        PageCsv.Cell(value, alwaysQuote: true);
}
