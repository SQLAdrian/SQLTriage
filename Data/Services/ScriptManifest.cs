/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// What the DDL journal stores for a script install (C4.2, lane service-first-u8-stage2 ruling R5, critics B-08/B-10).
    /// A shipped script is identified, not copied: the statement is a manifest with its hash. An operator-supplied script
    /// (its hash is not the release's, <see cref="ScriptHashSource.OperatorSupplied"/>) is stored in full, because no
    /// release record can say what it was (B-20: about 1.5 MB per server per run for an edited sp_Blitz).
    ///
    /// <para><see cref="Statement"/>, newline-separated:
    /// <c>-- script &lt;file&gt; sha256=&lt;ScriptHash.Of&gt; bytes=&lt;UTF-8 bytes of the text&gt; batches=&lt;k&gt;</c>,
    /// <c>-- app version &lt;assembly version&gt;</c> (never called a build number: the committed build number is not the
    /// build's), <c>-- source &lt;hashSource&gt;</c>, <c>-- installs: &lt;Schema.Name (Kind), ...&gt;</c>, the execution
    /// parameters, and for an operator-supplied script the full text. <c>batches</c> counts the batches whose Trim() is
    /// non-empty, i.e. what is sent. <see cref="Details"/> = the ACTIVE setting changes, one per line, then any web request
    /// the script makes from the SQL Server.</para>
    /// </summary>
    public sealed record ScriptManifest(string Statement, string Details, string Header)
    {
        /// <summary>The procedures in master.dbo the script's own text creates or alters, as ScriptDom read them. The
        /// post-install check (<see cref="DiagnosticProcedureInstallCheck"/>) runs over these.</summary>
        public IReadOnlyList<string> InstalledProcedures { get; init; } = Array.Empty<string>();

        /// <summary>ScriptDom could not parse the whole script, so <see cref="InstalledProcedures"/> may be short or empty.</summary>
        public bool ScriptParseFailed { get; init; }

        public static ScriptManifest For(string scriptFile, IReadOnlyList<string> sentBatches, string scriptText,
            string? executionParameters, string hashSource)
        {
            scriptText ??= "";
            var sha = ScriptHash.Of(scriptText);
            var bytes = new UTF8Encoding(false).GetByteCount(scriptText);
            var batches = (sentBatches ?? Array.Empty<string>()).Count(b => !string.IsNullOrWhiteSpace(b));
            var version = typeof(ScriptManifest).Assembly.GetName().Version?.ToString() ?? "unknown";
            var disclosure = RawDiagnosticsDisclosure.Analyse(scriptFile, scriptText, executionParameters);

            var header = new StringBuilder()
                .Append("-- script ").Append(scriptFile).Append(" sha256=").Append(sha)
                .Append(" bytes=").Append(bytes).Append(" batches=").Append(batches).Append('\n')
                .Append("-- app version ").Append(version).Append('\n')
                .Append("-- source ").Append(hashSource)
                .ToString();

            var sb = new StringBuilder(header).Append('\n')
                .Append("-- installs: ")
                .Append(disclosure.Objects.Count == 0 ? "(none found)" : string.Join(", ", disclosure.Objects.Select(o => o.ToString())));
            if (disclosure.ParseFailed) sb.Append(" (the script did not parse whole; the list may be short)");
            sb.Append('\n').Append(executionParameters ?? "");
            if (string.Equals(hashSource, ScriptHashSource.OperatorSupplied, StringComparison.Ordinal))
                sb.Append('\n').Append(scriptText);

            var details = disclosure.SettingChanges.Where(c => c.ActiveForExecLine).Select(c => c.ToString())
                .Concat(disclosure.WebRequests.Select(w => "web request from the SQL Server to " + w));

            return new ScriptManifest(sb.ToString(), string.Join("\n", details), header)
            {
                InstalledProcedures = disclosure.Objects
                    .Where(o => o.Kind == DisclosedKind.Procedure
                        && string.Equals(o.Database, "master", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase))
                    .Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                ScriptParseFailed = disclosure.ParseFailed,
            };
        }

        /// <summary>The statement journalled for the RUN step (B-10): the manifest's first three lines and the text sent.</summary>
        public string RunStatement(string sentText) => Header + "\n" + sentText;
    }
}
