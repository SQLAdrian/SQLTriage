/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SQLTriage.Data.Services.Licensing;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The SQLDBA.ORG default drop. Account, container and prefix are CODE, never bundle data, so a bundle may supply
    /// ONLY the token and can never redirect an upload, whether or not the bundle is signed (bundle signature checks
    /// live where the bundle is loaded, not here). Census: SqldbaDefaultUploadTests (host and path come from here).
    /// </summary>
    internal static class SqldbaDefaultUpload
    {
        /// <summary>The <c>AzureBlobExport:AuthMode</c> value that selects this drop.</summary>
        public const string AuthModeMarker = "sqldba-default";
        public const string ProductionAccount = "sqldbaorgstorage";
        public const string Prefix = "ready";
        public const string PaidContainer = "sqlt-paid";
        public const string CommunityContainer = "sqlt-community";

        /// <summary>
        /// The largest file a marker-mode upload sends. Every marker-mode upload is ONE Put Blob: a create-only token
        /// refuses block uploads (403) and every overwrite, so a file is never split into blocks and a larger file is
        /// refused with a clear message instead. 256 MiB is the Azure SDK's own Put Blob ceiling for older service
        /// versions (Azure.Storage.Blobs 12.29.2, Constants.Blob.Block.Pre_2019_12_12_MaxUploadBytes, measured), so a
        /// single Put Blob of this size is accepted by every service version. Census: SqldbaDefaultUploadTests.MarkerUploadIsOnePutBlob
        /// (one Put Blob) and SqldbaDefaultUploadTests.AFileOverTheCapIsRefusedAndNothingIsSent (the refusal).
        /// </summary>
        public const long MaxSinglePutBytes = 256L * 1024 * 1024;

        /// <summary>
        /// The blob name a marker-mode upload uses: the caller's name with "_" and 8 random hex characters inserted
        /// before the leaf's extension (ready/x_20261008_020000.csv becomes ready/x_20261008_020000_1a2b3c4d.csv; a
        /// later ".gz" goes after it). The drop's containers are shared and the token is create-only, so without it two
        /// installs that export a same-named server at the same second compete for one name and the second file is
        /// refused. A fresh suffix per call. The SDK's own retry reuses its request and so the name: a lost response can
        /// still meet a 403 on a file that was stored. Census: SqldbaDefaultUploadTests.TwoInstallsNeverShareABlobName.
        /// </summary>
        internal static string WithUploadSuffix(string blobName)
        {
            var suffix = "_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            var leafStart = blobName.LastIndexOf('/') + 1;
            var dot = blobName.LastIndexOf('.');
            return dot > leafStart ? blobName.Insert(dot, suffix) : blobName + suffix;
        }

#if DEBUG
        /// <summary>
        /// DEBUG ONLY: points the default drop at a TEST storage account for the lane's live exercise. Absent from every
        /// Release assembly.
        /// </summary>
        public static string AccountName =>
            Environment.GetEnvironmentVariable("SQLTRIAGE_DROP_TARGET") is { Length: >= 3 and <= 24 } t
                && t.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
                ? t : ProductionAccount;
#else
        public static string AccountName => ProductionAccount;
#endif

        /// <summary>
        /// The container for this install: only a customer edition (<see cref="FullTierState.Available"/>) writes to the
        /// paid container; free, demo and no-bundle installs write to the community container. Tiers never share one.
        /// </summary>
        public static string ContainerFor(FullTierState state) =>
            state == FullTierState.Available ? PaidContainer : CommunityContainer;

        /// <summary>
        /// SHA-256 (hex, lower) of UTF-8 of Uri.UnescapeDataString(&lt;sig&gt;) of EVERY retired default token, all already
        /// public. Used only to migrate configs written by earlier builds. Two shipped: st 2026-06-03 / se 2028-06-03
        /// (from June 2026) and st 2023-04-05 / se 2033-06-04 (March to June 2026). Census: LegacySqldbaTokenMigrationTests.
        /// </summary>
        internal static readonly IReadOnlySet<string> LegacySigSha256 = new HashSet<string>(StringComparer.Ordinal)
        {
            "b023162f651e63acbe570a5c3e62ce4be7aeba3f1d73ae432ee808e32b03b980",
            "bf32e00dc70103bd1ffcdc26b60ee4514ec87d5f891b2885a01e73b8d5c544eb",
        };

        // TEST SEAM. Null everywhere except inside a test that called OverrideSigHashForThisAsyncFlow. An AsyncLocal,
        // so it changes only the calling test's flow. No product code sets it (UploadSinkRedactionCensusTests checks
        // that from the IL).
        private static readonly AsyncLocal<Func<string?, string?>?> SigHashForThisFlow = new();

        /// <summary>
        /// TEST SEAM. Replaces <see cref="CanonicalSigHash"/> for the calling async flow until disposed, so a test can
        /// present each retired token's hash without holding the token. Never called by product code.
        /// </summary>
        internal static IDisposable OverrideSigHashForThisAsyncFlow(Func<string?, string?> hash)
        {
            var previous = SigHashForThisFlow.Value;
            SigHashForThisFlow.Value = hash;
            return new SeamRestore(() => SigHashForThisFlow.Value = previous);
        }

        internal sealed class SeamRestore : IDisposable
        {
            private readonly Action _restore;
            public SeamRestore(Action restore) => _restore = restore;
            public void Dispose() => _restore();
        }

        /// <summary>Parse the query, take <c>sig</c>, unescape it, SHA-256 the UTF-8, lower hex; null when there is no sig.</summary>
        public static string? CanonicalSigHash(string? sas)
        {
            if (SigHashForThisFlow.Value is { } seam) return seam(sas);
            if (string.IsNullOrEmpty(sas)) return null;
            foreach (var part in sas.TrimStart('?').Split('&'))
            {
                if (!part.StartsWith("sig=", StringComparison.Ordinal) || part.Length == 4) continue;
                var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(part[4..])));
                return Convert.ToHexString(bytes).ToLowerInvariant();
            }
            return null;
        }

        internal static bool IsLegacyDefault(string? sas, IReadOnlySet<string> hashes) =>
            CanonicalSigHash(sas) is { } h && hashes.Contains(h);

        /// <summary>
        /// The same rules as the corpus mint (CredentialFileInput.TryValidateDropToken), verbatim: no '?', '#',
        /// whitespace or control characters; a query string; sv, sig and si present (policy-backed); sp, IF PRESENT, a
        /// subset of "acw" (a policy that carries the permissions makes Azure require sp to be absent); sr, if present,
        /// "c" or "d"; spr, if present, "https"; and si starts with <paramref name="expectedContainer"/> + "-", so a token
        /// minted for the other container (or for raw) is refused here as unavailable, never reported as refused by the
        /// service. <paramref name="reason"/> never contains the token; it may name the policy.
        /// </summary>
        public static bool TryValidateDropToken(string? sas, string expectedContainer, out string reason)
        {
            if (string.IsNullOrEmpty(sas)) { reason = "the upload token is empty."; return false; }
            if (sas.Contains('?')) { reason = "the upload token must not contain '?' (give the query string only)."; return false; }
            if (sas.Contains('#')) { reason = "the upload token must not contain '#'."; return false; }
            if (sas.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            { reason = "the upload token contains whitespace or a control character."; return false; }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in sas.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) { reason = "the upload token is not a query string (a part has no name=value)."; return false; }
                map[part[..eq]] = part[(eq + 1)..];
            }

            foreach (var required in new[] { "sv", "sig", "si" })
                if (!map.TryGetValue(required, out var v) || v.Length == 0)
                {
                    reason = required == "si"
                        ? "the upload token has no 'si': it must be backed by a stored access policy."
                        : $"the upload token has no '{required}'.";
                    return false;
                }
            if (map.TryGetValue("sp", out var sp) && (sp.Length == 0 || sp.Any(c => "acw".IndexOf(c) < 0)))
            { reason = "the upload token's 'sp' grants more than add/create/write (read, list and delete are refused)."; return false; }
            if (map.TryGetValue("sr", out var sr) && sr != "c" && sr != "d")
            { reason = "the upload token's 'sr' must be c or d."; return false; }
            if (map.TryGetValue("spr", out var spr) && spr != "https")
            { reason = "the upload token's 'spr' must be https."; return false; }

            var policy = map["si"];
            if (!policy.StartsWith(expectedContainer + "-", StringComparison.Ordinal))
            {
                reason = $"the upload token's policy (si={policy}) is not for container {expectedContainer}.";
                return false;
            }

            reason = string.Empty;
            return true;
        }
    }
}
