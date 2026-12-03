/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Tests
{
    internal static class SetCookieText
    {
        // Describes Set-Cookie header lines for a failure message WITHOUT their values (lane tests-print-set-cookie-values,
        // 2026-10-21). Guarded by SetCookieTextTests (the unit tests and the source tripwire).
        public static string Describe(IEnumerable<string> setCookieHeaders)
        {
            if (setCookieHeaders is null)
                return "(none)";

            var parts = setCookieHeaders.Select(DescribeOne).ToList();
            return parts.Count == 0 ? "(none)" : string.Join(" | ", parts);
        }

        private static string DescribeOne(string? header)
        {
            var h = header ?? string.Empty;
            var eq = h.IndexOf('=');
            if (eq < 0)
                return h.Trim();

            var name = h[..eq].Trim();
            var rest = h[(eq + 1)..];
            var cleared = rest.Length == 0 || rest.StartsWith(';');
            return cleared ? name + " (cleared)" : name + " (set)";
        }
    }
}
