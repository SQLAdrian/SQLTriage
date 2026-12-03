/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE ONE blob-name rule for every upload (lane bundle-chain-ingest-hardening, member M3, invariant I3): every blob name
    /// SQLTriage uploads passes the SQLDBA.ORG chain's allow-list and keeps its route keyword. The chain (ops
    /// <c>scripts/sqldba-data-tasks/SQLDBA_data_tasks.hardened-draft.ps1</c>, <c>Test-BlobNameSafe</c>) accepts a leaf only
    /// when it matches <c>\A[A-Za-z0-9._ -]+\z</c> case-sensitively, is at most 200 characters, does not start with '.' or
    /// ' ', does not end with '.' or ' ', and is no Windows device stem; any other name is refused at listing and never
    /// imported. <see cref="AzureBlobExportService"/> calls <see cref="ForUpload"/> once, in <c>UploadCsvAsync</c>, which every
    /// upload path goes through (the export members and <c>UploadLocalCsvAsync</c>, hence every product caller), BEFORE the
    /// marker-mode suffix and the ".gz" are added; <see cref="SuffixReserve"/> keeps room for both.
    ///
    /// <para>Rules, in order, on the leaf (the part after the last '/'; the prefix is code and left as it is): a leaf that
    /// already passes, with room for the suffix, is returned BYTE-IDENTICAL; otherwise each character outside the allowed set
    /// becomes '_' (an accented letter loses its accent first: NFKD, combining marks dropped), a leaf starting with '.' or ' '
    /// gets a leading '_' and a trailing '.' or ' ' becomes '_', a device stem gets a leading '_', and a leaf over the budget is shortened in its FREE text only: the
    /// route keywords the chain routes on (VulnerabilityAssessment, quickview, sp_triage, sqldba_sqlmagic, _sp_Blitz_ and the
    /// known no-importer names), the trailing timestamp and the extension are kept. It never throws: any input, including
    /// null, gives a name the chain accepts.</para>
    ///
    /// <para>Guards: <c>UploadBlobNameTests</c> (the hostile set of meta <c>tools/nz-residency/Test-NzKitBlobNames.ps1</c>
    /// plus the N2-N6 shapes, through this class AND through a C# copy of the chain's rule; every upload path's real PUT
    /// leaf) and <c>SqldbaDefaultUploadTests.TwoInstallsNeverShareABlobName</c> (an already-safe name is unchanged). The
    /// copy of the chain's rule is held in the test, not here, so the test cannot pass by reading this class. The
    /// cross-repo tripwire that the copy still equals the loader is meta <c>tools/nz-residency/Test-AppBlobNameRule.ps1</c>.</para>
    /// </summary>
    internal static class UploadBlobName
    {
        /// <summary>The chain's maximum leaf length (Test-BlobNameSafe).</summary>
        public const int MaxLeafLength = 200;

        /// <summary>Room kept for what <c>UploadCsvAsync</c> adds after this rule: "_" + 8 hex (marker mode) and ".gz".</summary>
        public const int SuffixReserve = 12;

        /// <summary>The largest leaf this rule returns.</summary>
        public const int Budget = MaxLeafLength - SuffixReserve;

        private const string AllowedPattern = @"\A[A-Za-z0-9._ -]+\z";
        private static readonly Regex Allowed = new(AllowedPattern, RegexOptions.CultureInvariant);
        private static readonly Regex DeviceStem = new(@"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // The timestamp forms the product writes at the end of a stem: yyyyMMdd_HHmmss (scripts), yyyyMMdd-HHmmss (exports),
        // yyyy-MM-dd-HHmmss (Vulnerability Assessment), each optionally followed by more digits.
        private static readonly Regex TrailingStamp = new(@"_(\d{8}[_-]\d{6}|\d{4}-\d{2}-\d{2}-\d{6})\d*\z", RegexOptions.CultureInvariant);
        // The chain's route keywords (Get-FileRoutes) and its known no-importer names: never cut.
        private static readonly string[] Keywords =
        {
            "VulnerabilityAssessment", "quickview", "sqldba_sqlmagic", "sp_triage", "_sp_Blitz_",
            "sp_PerfCheck", "stpChecklist_Seguranca", "sp_ineachdb", "Check_BP_Servers",
        };

        /// <summary>The blob name with its leaf made chain-safe; the prefix (anything up to the last '/') is unchanged.</summary>
        public static string ForUpload(string? blobName)
        {
            var name = blobName ?? string.Empty;
            var cut = name.LastIndexOf('/');
            return cut < 0 ? SafeLeaf(name) : name.Substring(0, cut + 1) + SafeLeaf(name.Substring(cut + 1));
        }

        /// <summary>A leaf the chain accepts, keeping room for <see cref="SuffixReserve"/>. Never throws.</summary>
        public static string SafeLeaf(string? leaf)
        {
            var s = leaf ?? string.Empty;
            if (IsSafe(s) && s.Length <= Budget)
                return s;

            s = MapCharacters(s);
            if (s.Length == 0) s = "upload";
            s = FixEnds(s, prefixLead: true);
            if (DeviceStem.IsMatch(s)) s = "_" + s;
            if (s.Length > Budget) s = Shorten(s);
            if (s.Length > Budget) s = s.Substring(0, Budget);   // only reachable when the kept text alone is over budget
            return FixEnds(s, prefixLead: false);              // a cut can expose an end: fix it in place, length unchanged
        }

        /// <summary>The chain's rule on a final leaf, as this class reads it (the test holds its own copy).</summary>
        public static bool IsSafe(string? leaf) =>
            !string.IsNullOrEmpty(leaf)
            && leaf.Length <= MaxLeafLength
            && Allowed.IsMatch(leaf)
            && !leaf.StartsWith('.') && !leaf.StartsWith(' ')
            && !leaf.EndsWith('.') && !leaf.EndsWith(' ')
            && !DeviceStem.IsMatch(leaf);

        private static string MapCharacters(string s)
        {
            string decomposed;
            try { decomposed = s.Normalize(NormalizationForm.FormKD); }
            catch (ArgumentException) { decomposed = s; }   // an unpaired surrogate: map it below, never throw
            var sb = new StringBuilder(decomposed.Length);
            for (int i = 0; i < decomposed.Length; i++)
            {
                char c = decomposed[i];
                if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or ' ' or '-')
                {
                    sb.Append(c);
                    continue;
                }
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                    continue;   // the accent of a decomposed letter: the letter itself was kept
                if (char.IsHighSurrogate(c) && i + 1 < decomposed.Length && char.IsLowSurrogate(decomposed[i + 1]))
                    i++;        // one '_' for one character outside the BMP
                sb.Append('_');
            }
            return sb.ToString();
        }

        // A leaf may not start or end with '.' or ' '. A leading one gets '_' IN FRONT (prefixLead), so the rest is kept as
        // written ("...csv" -> "_...csv": '.' mid-name is allowed and the extension survives); otherwise, and for every
        // trailing one, the character itself becomes '_'.
        private static string FixEnds(string s, bool prefixLead)
        {
            if (s.Length == 0) return "upload";
            var chars = s.ToCharArray();
            for (int i = chars.Length - 1; i >= 0 && (chars[i] == '.' || chars[i] == ' '); i--) chars[i] = '_';
            if (chars[0] == '.' || chars[0] == ' ')
            {
                if (prefixLead) return "_" + new string(chars);
                chars[0] = '_';
            }
            return new string(chars);
        }

        // Shortens the stem's FREE text until the leaf fits the budget. Kept: every keyword occurrence, the trailing
        // timestamp and the extension (the text after the last '.', when it is short).
        private static string Shorten(string s)
        {
            var dot = s.LastIndexOf('.');
            var ext = dot > 0 && s.Length - dot <= 8 ? s.Substring(dot) : string.Empty;
            var stem = s.Substring(0, s.Length - ext.Length);
            var keep = new bool[stem.Length];
            foreach (var kw in Keywords)
            {
                for (int at = stem.IndexOf(kw, StringComparison.OrdinalIgnoreCase); at >= 0;
                     at = stem.IndexOf(kw, at + 1, StringComparison.OrdinalIgnoreCase))
                    for (int k = at; k < at + kw.Length; k++) keep[k] = true;
            }
            var stamp = TrailingStamp.Match(stem);
            if (stamp.Success)
                for (int k = stamp.Index; k < stem.Length; k++) keep[k] = true;

            var over = stem.Length + ext.Length - Budget;
            // Remove free characters from the longest free run, one run at a time, until it fits.
            while (over > 0)
            {
                int bestStart = -1, bestLen = 0, runStart = -1;
                for (int k = 0; k <= stem.Length; k++)
                {
                    bool free = k < stem.Length && !keep[k];
                    if (free && runStart < 0) runStart = k;
                    if (!free && runStart >= 0)
                    {
                        if (k - runStart > bestLen) { bestLen = k - runStart; bestStart = runStart; }
                        runStart = -1;
                    }
                }
                if (bestLen == 0) break;   // nothing free is left: the final Substring in SafeLeaf applies
                // Cut the INTERIOR of the run, keeping its first and last character, so the separators next to a kept
                // keyword or stamp stay ("..._sp_triage_...", not "...ssp_triage_..."); a run of 1 or 2 goes whole.
                int take, removeAt;
                if (bestLen > 2) { take = Math.Min(over, bestLen - 2); removeAt = bestStart + 1 + (bestLen - 2 - take); }
                else { take = Math.Min(over, bestLen); removeAt = bestStart; }
                stem = stem.Remove(removeAt, take);
                var nk = new List<bool>(keep); nk.RemoveRange(removeAt, take); keep = nk.ToArray();
                over -= take;
            }
            return stem + ext;
        }
    }
}
