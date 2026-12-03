/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Globalization;
using System.Net;
using System.Net.Http;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// A Graph call (the token request or sendMail) answered with an error status. INV-AUTH (lane
    /// handled-exception-text-in-results-and-api, build round 3, 2026-10-27): the product reduced the remote body to its
    /// status in an earlier lane (R2-2: the body goes to the log through <see cref="ChannelErrorText.Body"/>), so
    /// "Graph API returned 500" is the product's own sentence. It was an <see cref="HttpRequestException"/> built from the
    /// status, and the channel's catch composed it into the house sentence. It is an HttpRequestException still, and it is
    /// registered in <see cref="SafeErrorText.AuthoredRefusals"/>. Its only constructor takes no string: the message is a
    /// literal and the status NUMBER, so it can carry no remote text. <c>ChannelErrorTextTests</c> pins both sentences.
    /// </summary>
    public sealed class ChannelHttpStatusException : HttpRequestException
    {
        /// <param name="tokenRequest">True for the token request, false for a Graph API call.</param>
        /// <param name="status">The HTTP status the remote answered with.</param>
        public ChannelHttpStatusException(bool tokenRequest, int status)
            : base(Describe(tokenRequest, status), null, (HttpStatusCode)status) { }

        /// <summary>The sentence: a literal and the status number only.</summary>
        internal static string Describe(bool tokenRequest, int status)
            => (tokenRequest ? "Token request failed " : "Graph API returned ") + status.ToString(CultureInfo.InvariantCulture);
    }
}
