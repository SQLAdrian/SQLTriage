/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Text.RegularExpressions;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// One redactor for every text that could carry a SAS signature: an upload's failure or success text, a log
    /// argument, page state, a toast, a scheduled task's delivery issue. The token must never reach any of them.
    /// Census: UploadSinkRedactionCensusTests (the IL census over the upload paths, and the per-catch facts for the
    /// Settings, DiagnosticScriptRunner and ScheduledTaskEngine catches) and AzureBlobExportSecretTwinTests (the
    /// behavioural facts: the result setter, azcopy output, BlobUri, the Settings per-file failure and the
    /// DiagnosticScriptRunner toast).
    /// </summary>
    public static class SasRedactor
    {
        private static readonly Regex Sig = new(@"(?i)(sig(=|%3D))[^&\s""'<>]+", RegexOptions.Compiled);

        /// <summary>The text with every <c>sig=</c> value replaced by <c>REDACTED</c>; null stays null.</summary>
        public static string? Redact(string? text) => text is null ? null : Sig.Replace(text, "$1REDACTED");

        /// <summary>
        /// The one text an upload-path catch may log or show for an exception: its type and its redacted message.
        /// Never hand the exception object itself to ILogger: a blob request's message can carry the SAS-bearing URI.
        /// </summary>
        public static string Describe(Exception ex) => $"{ex.GetType().Name}: {Redact(ex.Message)}";
    }
}
