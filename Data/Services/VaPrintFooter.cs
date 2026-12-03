/* In the name of God, the Merciful, the Compassionate */

#nullable enable

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Builder for the injected Vulnerability Assessment print footer (lane va-print-footer-nowrap).
    /// INV-1: all segments are single-line (white-space: nowrap) and bar height is fixed at 22px;
    /// if the server list is long, only the server-list span shortens with text-overflow: ellipsis,
    /// while the print date/time span never shrinks (flex: none; white-space: nowrap).
    /// INV-2: footer markup and style live in this one testable builder.
    /// Finding A: backslashes in instance names (e.g. MSI\OLD2017) are escaped for the JS string literal.
    /// </summary>
    internal static class VaPrintFooter
    {
        internal const string FooterId = "va-pdf-footer";

        internal const string ContainerStyle =
            "position:fixed;bottom:0;left:0;right:0;height:22px;display:flex;justify-content:space-between;align-items:center;" +
            "padding:0 14px;font-size:8px;font-family:Arial,sans-serif;color:#555;border-top:2px solid #6366f1;" +
            "background:linear-gradient(to right,#f8f7ff,#ffffff);z-index:9999;white-space:nowrap;overflow:hidden;";

        internal const string BrandSpanStyle =
            "font-weight:700;color:#6366f1;white-space:nowrap;flex:0 0 auto;";

        internal const string MiddleGroupStyle =
            "color:#444;display:inline-flex;align-items:center;justify-content:center;white-space:nowrap;flex:1 1 auto;min-width:0;overflow:hidden;margin:0 10px;";

        internal const string ServerListSpanStyle =
            "white-space:nowrap;flex:0 1 auto;min-width:0;overflow:hidden;text-overflow:ellipsis;";

        internal const string DateSpanStyle =
            "white-space:nowrap;flex:none;";

        internal const string RightSpanStyle =
            "color:#888;font-style:italic;white-space:nowrap;flex:0 0 auto;";

        /// <summary>
        /// Escapes backslashes, single quotes, and line terminators for injection into a single-quoted JavaScript string literal.
        /// Fixes Finding A where named instances with backslashes (e.g. MSI\OLD2017) had backslashes dropped by JavaScript.
        /// </summary>
        internal static string JsEscape(string s) =>
            s.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "\\r").Replace("\n", "\\n");

        /// <summary>
        /// Splits an HTML-encoded report label (<c>"SQL Vulnerability Assessment \u2014 {servers} \u2014 {date}"</c>)
        /// into the server-list prefix and the trailing <c>" \u2014 {date}"</c> suffix so that only the server list
        /// shrinks with an ellipsis while the print date/time stays in its own non-shrinking span.
        /// </summary>
        internal static (string ServerListPart, string DatePart) SplitReportLabel(string reportLabel)
        {
            const string sep = " \u2014 ";
            var first = reportLabel.IndexOf(sep, System.StringComparison.Ordinal);
            var last = reportLabel.LastIndexOf(sep, System.StringComparison.Ordinal);
            if (last > 0 && last > first)
            {
                return (reportLabel.Substring(0, last), reportLabel.Substring(last));
            }
            return (reportLabel, string.Empty);
        }

        /// <summary>
        /// Builds the JavaScript to inject the fixed-height, single-line VA print footer.
        /// Callers MUST HTML-encode <paramref name="reportLabel"/> and <paramref name="footerRight"/>
        /// before calling this method, because they are placed into <c>innerHTML</c>.
        /// </summary>
        internal static string BuildInstallScript(string reportLabel, string footerRight)
        {
            var (serverListPart, datePart) = SplitReportLabel(reportLabel);
            return BuildInstallScript(serverListPart, datePart, footerRight);
        }

        /// <summary>
        /// Builds the JavaScript to inject the fixed-height, single-line VA print footer with explicit server-list and date spans.
        /// Callers MUST HTML-encode <paramref name="serverListLabel"/>, <paramref name="dateLabel"/>, and <paramref name="footerRight"/>
        /// before calling this method, because they are placed into <c>innerHTML</c>.
        /// </summary>
        internal static string BuildInstallScript(string serverListLabel, string dateLabel, string footerRight)
        {
            var escapedServerList = JsEscape(serverListLabel);
            var escapedDate = JsEscape(dateLabel);
            var escapedRight = JsEscape(footerRight);

            return "document.body.classList.add('va-printing');" +
                   $"var f=document.createElement('div');f.id='{FooterId}';" +
                   $"f.style='{ContainerStyle}';" +
                   $"f.innerHTML='<span style=\"{BrandSpanStyle}\"><i class=\"fa-solid fa-shield-halved\" style=\"font-size:10px;\"></i> SQLTriage</span>" +
                   $"<span style=\"{MiddleGroupStyle}\"><span style=\"{ServerListSpanStyle}\">{escapedServerList}</span><span style=\"{DateSpanStyle}\">{escapedDate}</span></span>" +
                   $"<span style=\"{RightSpanStyle}\">{escapedRight}</span>';" +
                   "document.body.appendChild(f);";
        }
    }
}
