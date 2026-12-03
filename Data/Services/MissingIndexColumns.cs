/* In the name of God, the Merciful, the Compassionate */
using System.Collections.Generic;
using System.Text;

namespace SQLTriage.Data.Services;

/// <summary>Splits a missing-index DMV column list ("[a], [b]") into names, bracket-aware. The ONE splitter: used by
/// MissingIndexService (full edition only) and QueryContextJoin (both editions), so it lives in a file both compile.</summary>
internal static class MissingIndexColumns
{
    public static List<string> Parse(string? bracketed)
    {
        if (string.IsNullOrWhiteSpace(bracketed)) return new();
        var tokens = new List<string>();
        var sb = new StringBuilder();
        bool inBracket = false;
        for (int i = 0; i < bracketed.Length; i++)
        {
            char ch = bracketed[i];
            if (!inBracket)
            {
                if (ch == '[') { inBracket = true; continue; }
                if (ch == ',') { AddToken(tokens, sb); continue; }
                sb.Append(ch);            // unbracketed (shouldn't occur for DMV output, but be faithful)
            }
            else
            {
                if (ch == ']')
                {
                    if (i + 1 < bracketed.Length && bracketed[i + 1] == ']') { sb.Append(']'); i++; continue; } // escaped ]]
                    inBracket = false;     // closing bracket — restores the real name (incl. any inner ',' or ']')
                    continue;
                }
                sb.Append(ch);
            }
        }
        AddToken(tokens, sb);
        return tokens;
    }

    private static void AddToken(List<string> tokens, StringBuilder sb)
    {
        var t = sb.ToString().Trim();
        if (t.Length > 0) tokens.Add(t);
        sb.Clear();
    }
}
