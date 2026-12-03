/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services
{
    // BM:ChannelErrorText.Class - log hygiene for a remote channel's response body
    /// <summary>
    /// INV-LE, the channel half (lane bundle-lan-error-text, 2026-10-26; narrowed in fix round 2, R2-2). A remote channel's
    /// response body (Graph, a webhook, Teams, Slack, PagerDuty, ServiceNow) NEVER reaches client-visible text:
    /// <see cref="ChannelDispatchResult.Detail"/>, a channel test result and a thrown message carry the status form only
    /// ("HTTP 500", "Token request failed 500"). The body goes to the LOG only, through <see cref="Body"/>, which (a) removes
    /// every configured secret of that channel by exact match, (b) runs <see cref="SasRedactor.Redact"/>, and (c) caps the
    /// text at <see cref="MaxChars"/> with a "..." suffix. Exact match is log hygiene, not a disclosure boundary: a body can
    /// echo a secret in another encoding, which is why it no longer reaches a page.
    ///
    /// <para><b>Guards (real class names).</b> <c>ChannelErrorTextTests</c> (through the real NotificationChannelService
    /// over a fake HTTP handler: the dispatch result is exactly the status form; the log line carries the capped body
    /// without the secret) and <c>ChannelBodyCensusTests</c> (every <c>HttpContent.ReadAsStringAsync</c> result in
    /// NotificationChannelService flows only to a logger call, directly or through this method, or to a JSON parse; IL).</para>
    /// </summary>
    public static class ChannelErrorText
    {
        /// <summary>The cap, the same as the hand-copied 200-character caps this replaces.</summary>
        public const int MaxChars = 200;

        /// <summary>What replaces a configured secret found in a body.</summary>
        public const string SecretMark = "[secret removed]";

        /// <summary>
        /// The body made safe to store and show: configured secrets removed (longest first, exact, ordinal), SAS
        /// signatures redacted, then capped at <see cref="MaxChars"/> characters plus "...". Null or blank gives "".
        /// Secrets shorter than 4 characters are ignored: removing "a" would shred the text and protects nothing.
        /// </summary>
        public static string Body(string? body, IEnumerable<string?>? configuredSecrets)
        {
            if (string.IsNullOrWhiteSpace(body)) return string.Empty;
            var text = body;
            if (configuredSecrets is not null)
            {
                foreach (var secret in configuredSecrets
                             .Where(s => !string.IsNullOrEmpty(s) && s!.Length >= 4)
                             .Select(s => s!)
                             .Distinct(StringComparer.Ordinal)
                             .OrderByDescending(s => s.Length))
                {
                    text = text.Replace(secret, SecretMark, StringComparison.Ordinal);
                }
            }
            text = (SasRedactor.Redact(text) ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            return text.Length <= MaxChars ? text : text.Substring(0, MaxChars) + "...";
        }

        /// <summary>
        /// The secret values of a URL that may be echoed back: the whole URL, its path and query, and each query
        /// value. A webhook URL is itself the credential for Teams, Slack and most generic webhooks.
        /// </summary>
        public static IEnumerable<string?> UrlSecrets(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) yield break;
            yield return url;
            yield return url.TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) yield break;
            yield return uri.AbsoluteUri;
            if (uri.PathAndQuery.Length > 1) yield return uri.PathAndQuery;
            if (uri.AbsolutePath.Length > 1) yield return uri.AbsolutePath;
            if (uri.Query.Length > 1)
            {
                yield return uri.Query;
                foreach (var pair in uri.Query.TrimStart('?').Split('&'))
                {
                    var eq = pair.IndexOf('=');
                    if (eq >= 0 && eq < pair.Length - 1)
                    {
                        var value = pair[(eq + 1)..];
                        yield return value;
                        string? decoded = null;
                        try { decoded = Uri.UnescapeDataString(value); } catch (UriFormatException) { /* not valid percent-encoding: the raw value was already yielded above */ }
                        if (decoded is not null && decoded != value) yield return decoded;
                    }
                }
            }
        }
    }
}
