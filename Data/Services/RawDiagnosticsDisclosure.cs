/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>The kind of a database object a Full Diagnostics script installs.</summary>
    public enum DisclosedKind { Procedure, Function, View, Table, Type }

    /// <summary>An object a script's install batches create or alter (database master). Schema defaults to dbo.</summary>
    public sealed record DisclosedObject(string Schema, string Name, DisclosedKind Kind)
    {
        /// <summary>The database the object lives in. master for everything ScriptDom finds in the install batches; a
        /// footprint runtime object may name msdb (critic C-13). Stage 2b.</summary>
        public string Database { get; init; } = "master";

        /// <summary>schema.name, prefixed with the database when it is not master (C-13).</summary>
        public string Qualified =>
            string.Equals(Database, "master", StringComparison.OrdinalIgnoreCase) ? $"{Schema}.{Name}" : $"{Database}.{Schema}.{Name}";

        public override string ToString() => $"{Schema}.{Name} ({Kind})";
    }

    /// <summary>
    /// One <c>sp_configure</c> statement with a literal option name. <see cref="Value"/> is the second argument when it is
    /// an integer literal. <see cref="Condition"/> is the chain of IF predicates around it (null = unconditional).
    /// <see cref="ActiveForExecLine"/> is false only when a predicate of the exact shape <c>@P = &lt;integer literal&gt;</c>,
    /// on a parameter of the enclosing procedure, is FALSE for the effective value the EXEC line gives @P. Every other
    /// shape leaves it active: SQLTriage says "may", never "will not" (critic B-01).
    /// </summary>
    public sealed record SettingChange(string Option, int? Value, string? Condition, bool ActiveForExecLine)
    {
        /// <summary>When <see cref="ActiveForExecLine"/> is false: the parameter, the value the predicate wants and the
        /// value the EXEC line gives it, for the dialog's "not changed" line (B-01). Null when active. Stage 2b.</summary>
        public (string Parameter, int Want, int Effective)? InactiveBy { get; init; }

        public override string ToString() =>
            $"{Option} -> {(Value?.ToString() ?? "?")}{(Condition is null ? "" : " when " + Condition)}";
    }

    /// <summary>What a Full Diagnostics script does, read from its text without running it (C4/C5.1, stage 2a). The
    /// init properties are set by <see cref="RawDiagnosticsDisclosure.ForSelected"/> (stage 2b, critic C-05).</summary>
    public sealed record ScriptDisclosure(
        string ScriptFile,
        IReadOnlyList<DisclosedObject> Objects,
        IReadOnlyList<SettingChange> SettingChanges,
        IReadOnlyList<string> WebRequests,
        bool ParseFailed)
    {
        /// <summary>Set by ForSelected. Default TRUE (fail safe): a disclosure nobody compared to the footprint is not
        /// vouched for. True when the file's ScriptHash differs from the embedded footprint's sha256 for it, when the
        /// footprint has no entry for it, or when its text came from a signed script update (C-16).</summary>
        public bool EditedSinceMeasured { get; init; } = true;

        /// <summary>The footprint's runtimeObjects for this file; empty when EditedSinceMeasured or not measured.</summary>
        public IReadOnlyList<DisclosedObject> RuntimeObjects { get; init; } = Array.Empty<DisclosedObject>();

        /// <summary>True only when the file is unedited AND the footprint carries a measured runtimeObjects list for it.
        /// Default false (fail safe): the dialog then says the run-time objects were not measured.</summary>
        public bool RuntimeObjectsMeasured { get; init; }

        /// <summary>The script's text came from a signed SQLTriage script update (ScriptHashSource.SignedUpdate, C-16).</summary>
        public bool SignedUpdate { get; init; }

        /// <summary>The footprint's runtime objects for this file were read from the script, not measured on a server
        /// (<see cref="RawDiagnosticsFootprint.RuntimeObjectsNotMeasured"/>). The dialog says so.</summary>
        public bool RuntimeObjectsReadFromScript { get; init; }

        /// <summary>Set by ForSelected for an edited or updated script: the result tables the footprint lists for its shipped
        /// text. The footprint no longer measures them, so the clean-up does not remove them and names them as kept.</summary>
        public IReadOnlyList<DisclosedObject> UnmeasuredOutputTables { get; init; } = Array.Empty<DisclosedObject>();
    }

    /// <summary>
    /// Static analysis of a Full Diagnostics script with ScriptDom (lane service-first-u8-stage2, ruling R5; critics
    /// B-01, A-03, A-12). Read-only and offline: nothing here touches a server.
    /// <list type="bullet">
    /// <item><b>Objects</b>: what the install batches create or alter at the top level (inside no procedure, function or
    /// trigger body). A table whose base name starts with '#' is a temp table and is never disclosed, whatever its
    /// schema part (A-12: ScriptDom reports <c>dbo.#name</c>).</item>
    /// <item><b>SettingChanges</b>: every <c>sp_configure</c> with a literal option name, matched on the LAST identifier of
    /// the procedure name, so <c>sys.sp_configure</c> and <c>master.dbo.sp_configure</c> count (A-12), with B-01's IF
    /// resolution against the EXEC line.</item>
    /// <item><b>WebRequests</b> (A-03): when a script creates an HTTP OLE object (<c>sp_OACreate</c> with a progid naming
    /// HTTP) or calls <c>sp_OAMethod ... 'open'</c>, every string literal in it that is a whole http(s) URL.</item>
    /// </list>
    /// Guards: RawDiagnosticsDisclosureTests.
    /// </summary>
    public static class RawDiagnosticsDisclosure
    {
        private static readonly Regex UrlLiteral = new(@"^https?://\S+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static ScriptDisclosure Analyse(string scriptFile, string scriptText, string? executionParameters)
        {
            var objects = new List<DisclosedObject>();
            var changes = new List<SettingChange>();
            var urls = new List<string>();
            var progids = new List<string>();
            var opensUrl = false;
            var parseFailed = false;
            var execArgs = ParseExecLine(executionParameters);

            foreach (var batch in SqlGoBatchSplitter.Split(scriptText ?? "").Where(b => !string.IsNullOrWhiteSpace(b)))
            {
                var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(batch), out var errors);
                if (errors.Count > 0) parseFailed = true;
                if (tree is null) continue;
                var v = new Visitor(batch, execArgs);
                tree.Accept(v);
                objects.AddRange(v.Objects);
                changes.AddRange(v.Changes);
                urls.AddRange(v.Urls);
                progids.AddRange(v.HttpProgIds);
                opensUrl |= v.OpensUrl;
            }

            var web = new List<string>();
            if (progids.Count > 0 || opensUrl)
            {
                web.AddRange(urls.Distinct(StringComparer.OrdinalIgnoreCase));
                if (web.Count == 0)
                    web.AddRange(progids.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => $"{p} (URL not a literal)"));
            }

            return new ScriptDisclosure(
                scriptFile,
                objects.Distinct().ToList(),
                changes,
                web,
                parseFailed);
        }

        // ---- stage 2b (lane service-first-u8-stage2b, rulings R2/R3, critics C-05, C-13..C-16) ----
        // CLIENT-VISIBLE TEXT (CLAUDE.md rule 9: Adrian approves the wording; builder/dialog-text.txt is the rendered
        // whole). Every sentence the confirm step shows is built HERE, from the script files and the embedded
        // footprint, never typed into a page, so all three entry points show the same words.
        // Guards: RawDiagnosticsDisclosureTests (one row per sentence family), FullAuditConfirmRenderTests.

        /// <summary>The paper brief's fixed opening (U8-dd-safety.md:506), narrowed by gate GT-06 (fix-1): the list under
        /// it holds tables as well as procedures, so it says "objects".</summary>
        public const string OpeningLine = "These objects are created or updated in master on the target server:";
        /// <summary>U8-dd-safety.md:508 (r5a, Q5-8 (3)).</summary>
        public const string JournalLine = "Each install is recorded in the change journal (Change Ledger).";
        /// <summary>Beside a runtime object the footprint read from the script rather than measured.</summary>
        public const string NotMeasuredSuffix = "; read from the script, not measured on a server";
        /// <summary>The clean-up checkbox's label (R3).</summary>
        public const string CleanupCheckboxLabel = "Remove the diagnostic procedures and result tables when the run finishes";
        /// <summary>The reinstall checkbox's label (lane bundle-client-reported-sqltriage-bugs, Adrian 2026-11-02). Default off.</summary>
        public const string ReinstallCheckboxLabel = "Reinstall the diagnostic procedures and ignore earlier results";
        /// <summary>Shown while that box is ticked: DiagnosticProcedureInstallCheck drops before it installs.</summary>
        public const string ReinstallLine = "SQLTriage will drop and re-create the procedures these scripts install, on each server in this run, and run every script fresh. "
            + "Any permission granted on those procedures is lost. Earlier results are not reused.";
        /// <summary>U8-dd-safety.md:508-510.</summary>
        public const string CleanupLine = "These procedures and result tables stay on the server after the run unless you tick \"" + CleanupCheckboxLabel
            + "\". That removes only the procedures and tables this run created; any that were already there stay, and the "
            + "tables kept are named after the run.";

        /// <summary>The dialog title (R3, C-07): one server, or "&lt;n&gt; servers" for Run All.</summary>
        public static string TitleFor(string serverName) => $"What Full Diagnostics will change on {serverName}";

        /// <summary>
        /// The disclosure of each selected script, read exactly as the runner reads it
        /// (File.ReadAllText(baseDirectory/scripts/ScriptPath)). <see cref="ScriptDisclosure.EditedSinceMeasured"/> =
        /// the footprint has no hash for <see cref="RawDiagnosticsFootprint.KeyFor"/> or it differs from
        /// <see cref="ScriptHash.Of"/> of the text, or the text came from a signed script update; an unreadable file (or
        /// a path the runner refuses) is ParseFailed. Runtime objects come from the footprint only for an unedited file.
        /// </summary>
        public static IReadOnlyList<ScriptDisclosure> ForSelected(IEnumerable<ScriptConfiguration> scripts, string baseDirectory) =>
            ForSelected(scripts, baseDirectory, (key, sha) => ScriptHashSource.For(key, sha, baseDirectory));

        internal static IReadOnlyList<ScriptDisclosure> ForSelected(IEnumerable<ScriptConfiguration> scripts, string baseDirectory,
            Func<string, string, string> hashSource)
        {
            var list = new List<ScriptDisclosure>();
            foreach (var c in scripts ?? Enumerable.Empty<ScriptConfiguration>())
            {
                string text;
                try
                {
                    if (!DiagnosticScriptRunner.IsValidScriptPath(c.ScriptPath)) throw new InvalidOperationException("invalid path");
                    text = File.ReadAllText(Path.Combine(baseDirectory, "scripts", c.ScriptPath));
                }
                catch (Exception)
                {
                    list.Add(new ScriptDisclosure(c.ScriptPath, Array.Empty<DisclosedObject>(), Array.Empty<SettingChange>(),
                        Array.Empty<string>(), ParseFailed: true));
                    continue;
                }
                var d = Analyse(c.ScriptPath, text, c.ExecutionParameters);
                var key = RawDiagnosticsFootprint.KeyFor(c);
                var sha = ScriptHash.Of(text);
                var signed = string.Equals(hashSource(key, sha), ScriptHashSource.SignedUpdate, StringComparison.Ordinal);
                var shipped = RawDiagnosticsFootprint.ShippedSha256(key);
                var edited = signed || shipped is null || !string.Equals(shipped, sha, StringComparison.OrdinalIgnoreCase);
                var runtime = edited ? null : RawDiagnosticsFootprint.RuntimeObjects(key);
                list.Add(d with
                {
                    EditedSinceMeasured = edited,
                    SignedUpdate = signed,
                    RuntimeObjects = runtime ?? Array.Empty<DisclosedObject>(),
                    RuntimeObjectsMeasured = runtime is not null,
                    RuntimeObjectsReadFromScript = runtime is not null && RawDiagnosticsFootprint.RuntimeObjectsNotMeasured(key),
                    UnmeasuredOutputTables = edited
                        ? (RawDiagnosticsFootprint.RuntimeObjects(key) ?? Array.Empty<DisclosedObject>()).Where(o => o.Kind == DisclosedKind.Table).ToList()
                        : Array.Empty<DisclosedObject>(),
                });
            }
            return list;
        }

        private static string Lower(DisclosedKind k) => k.ToString().ToLowerInvariant();

        /// <summary>The setting line for one option across every selected script (B-01 per-option lines).</summary>
        internal static string? SettingLine(string option, IReadOnlyList<(string File, SettingChange Change)> all, string activeList)
        {
            var mine = all.Where(x => string.Equals(x.Change.Option, option, StringComparison.OrdinalIgnoreCase)).ToList();
            var active = mine.Where(x => x.Change.ActiveForExecLine).ToList();
            var tail = " SQLTriage reads it before each script and puts it back to that value when the script ends or stops early. "
                + $"If SQLTriage itself is closed mid-run, check it: SELECT name, value_in_use FROM sys.configurations WHERE name IN ({activeList}).";
            // Gate GT-02 (fix-1): an option with ANY active change is never "not changed"; the gated sentence is the last
            // branch, so it is reached only when every change to the option is inactive for the EXEC line.
            // Guard: RawDiagnosticsDisclosureConfirmTests.Shipped_sp_triage_options_read_may_be_switched_off.
            if (active.Any(x => x.Change.Value is > 0))
                return $"{option}: may be switched on during the run.{tail}";
            if (active.Any(x => x.Change.Value is null))
                return $"{option}: may be changed during the run.{tail}";
            if (active.Count > 0)
                return $"{option}: may be switched off during the run.{tail}";
            var inactive = mine.FirstOrDefault(x => !x.Change.ActiveForExecLine && x.Change.InactiveBy is not null);
            if (inactive.Change is { InactiveBy: { } by })
                return $"{option}: not changed with the current settings ({inactive.File} changes it only when {by.Parameter} = {by.Want}; "
                    + $"the EXEC line leaves it at {by.Effective}).";
            return null;
        }

        /// <summary>
        /// The whole confirm text, one sentence per line (R3; critics B-01, B-12, B-18, C-13, C-15, C-16; paper brief
        /// U8-dd-safety.md:479, :483, :506-510). Line 1 is <see cref="TitleFor"/>; the component shows it as the heading.
        /// </summary>
        public static string DescribeForConfirm(IReadOnlyList<ScriptDisclosure> disclosures, string serverName)
        {
            var ds = disclosures ?? Array.Empty<ScriptDisclosure>();
            var lines = new List<string> { TitleFor(serverName), OpeningLine };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in ds)
                foreach (var o in d.Objects)
                    if (seen.Add(o.Database + "." + o.Qualified + "/" + o.Kind))
                        lines.Add($"- {o.Qualified} ({Lower(o.Kind)}, installed by {d.ScriptFile})");
            foreach (var d in ds.Where(x => !x.EditedSinceMeasured))
                foreach (var o in d.RuntimeObjects)
                    if (seen.Add(o.Database + "." + o.Qualified + "/" + o.Kind))
                        lines.Add($"- {o.Qualified} ({Lower(o.Kind)}, created when {d.ScriptFile} runs{(d.RuntimeObjectsReadFromScript ? NotMeasuredSuffix : "")})");

            var all = ds.SelectMany(d => d.SettingChanges.Select(c => (d.ScriptFile, c))).ToList();
            var options = all.Select(x => x.c.Option).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // The options whose line says "may": listed in the by-hand check of every such line.
            var activeList = string.Join(", ", options.Where(o => SettingLine(o, all, "")?.Contains(": may be", StringComparison.Ordinal) == true)
                .Select(o => "'" + o + "'"));
            foreach (var o in options)
                if (SettingLine(o, all, activeList) is { } line) lines.Add(line);

            foreach (var d in ds)
                foreach (var w in d.WebRequests)
                {
                    const string notLiteral = " (URL not a literal)";
                    lines.Add(w.EndsWith(notLiteral, StringComparison.Ordinal)
                        ? $"{d.ScriptFile} makes the SQL Server open a web connection through {w[..^notLiteral.Length]}; the address is not written in the script."
                        : $"{d.ScriptFile} makes the SQL Server fetch {w}");
                }

            foreach (var d in ds)
            {
                if (d.ParseFailed)
                {
                    lines.Add($"SQLTriage could not read {d.ScriptFile}; review it before running.");
                    continue;
                }
                if (d.SignedUpdate)
                    lines.Add($"{d.ScriptFile}: This script was updated by a signed SQLTriage script update; objects it creates at run time were not measured.");
                else if (d.EditedSinceMeasured)
                    lines.Add($"{d.ScriptFile}: This script was changed on this install; objects it creates at run time were not measured.");
                else if (d.RuntimeObjectsMeasured && d.RuntimeObjectsReadFromScript)
                    lines.Add($"{d.ScriptFile}: The objects this script creates at run time were read from the script, not measured on a server.");
                else if (!d.RuntimeObjectsMeasured)
                    lines.Add($"{d.ScriptFile}: The objects this script creates at run time have not been measured.");
            }

            lines.Add(JournalLine);
            lines.Add(CleanupLine);

            var tables = ds.Where(x => !x.EditedSinceMeasured).SelectMany(x => x.RuntimeObjects)
                .Where(o => o.Kind == DisclosedKind.Table).Select(o => o.Qualified)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (tables.Count > 0)
                lines.Add($"Tables the scripts write their results to, kept unless the clean-up box is ticked: {string.Join(", ", tables)}.");

            var unmeasured = DiagnosticProcedureCleanup.KeptOutputTablesOf(ds).Select(o => o.Qualified).ToList();
            if (unmeasured.Count > 0)
                lines.Add($"Tables that stay even when the clean-up box is ticked, because their script changed after SQLTriage measured it: {string.Join(", ", unmeasured)}.");

            return string.Join("\n", lines);
        }

        /// <summary>The EXEC line's procedure (last identifier) and its NAMED integer-literal arguments.</summary>
        private sealed record ExecArgs(string? Procedure, IReadOnlyDictionary<string, int> Named);

        private static ExecArgs ParseExecLine(string? executionParameters)
        {
            var named = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(executionParameters)) return new ExecArgs(null, named);
            var tree = new TSql160Parser(true).Parse(new StringReader(executionParameters), out _);
            var finder = new ExecFinder();
            tree?.Accept(finder);
            if (finder.First is not { } exec) return new ExecArgs(null, named);
            var name = (exec.ExecutableEntity as ExecutableProcedureReference)?.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value;
            foreach (var p in exec.ExecutableEntity.Parameters)
                if (p.Variable?.Name is { } n && p.ParameterValue is IntegerLiteral lit && int.TryParse(lit.Value, out var iv))
                    named[n] = iv;
            return new ExecArgs(name, named);
        }

        private sealed class ExecFinder : TSqlFragmentVisitor
        {
            public ExecuteSpecification? First;
            public override void ExplicitVisit(ExecuteSpecification node) { First ??= node; base.ExplicitVisit(node); }
        }

        internal static string? LastIdentifier(ExecuteStatement node) =>
            (node.ExecuteSpecification?.ExecutableEntity as ExecutableProcedureReference)
                ?.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value;

        private sealed class Visitor : TSqlFragmentVisitor
        {
            private readonly string _text;
            private readonly ExecArgs _exec;
            private int _bodyDepth;
            private string? _procName;
            private Dictionary<string, int?> _procParams = new(StringComparer.OrdinalIgnoreCase);
            // Each frame: the predicate's text, whether it is resolved FALSE for the EXEC line, and (when false) why.
            private readonly Stack<(string Text, bool ResolvedFalse, (string, int, int)? By)> _conditions = new();

            public readonly List<DisclosedObject> Objects = new();
            public readonly List<SettingChange> Changes = new();
            public readonly List<string> Urls = new();
            public readonly List<string> HttpProgIds = new();
            public bool OpensUrl;

            public Visitor(string text, ExecArgs exec) { _text = text; _exec = exec; }

            private string TextOf(TSqlFragment f) =>
                f.StartOffset >= 0 && f.StartOffset + f.FragmentLength <= _text.Length
                    ? Regex.Replace(_text.Substring(f.StartOffset, f.FragmentLength), @"\s+", " ").Trim()
                    : f.GetType().Name;

            private void AddObject(SchemaObjectName? name, DisclosedKind kind)
            {
                if (_bodyDepth > 0 || name?.BaseIdentifier?.Value is not { } baseName) return;
                if (kind == DisclosedKind.Table && baseName.StartsWith("#", StringComparison.Ordinal)) return;
                Objects.Add(new DisclosedObject(name.SchemaIdentifier?.Value ?? "dbo", baseName, kind));
            }

            private void InBody(Action visitBase, SchemaObjectName? procName, IList<ProcedureParameter>? parameters)
            {
                var savedName = _procName;
                var savedParams = _procParams;
                if (procName is not null)
                {
                    _procName = procName.BaseIdentifier?.Value;
                    _procParams = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in parameters ?? Array.Empty<ProcedureParameter>())
                        if (p.VariableName?.Value is { } pn)
                            _procParams[pn] = p.Value is IntegerLiteral l && int.TryParse(l.Value, out var d) ? d : null;
                }
                _bodyDepth++;
                try { visitBase(); }
                finally
                {
                    _bodyDepth--;
                    _procName = savedName;
                    _procParams = savedParams;
                }
            }

            [SpConfigureSite(SpConfigureSiteKind.Display, SpConfigureSiteProfile.Both, "static analysis: reports the option names a shipped script passes to sp_configure, for the journal; decides nothing, sends nothing")]
            public override void ExplicitVisit(CreateProcedureStatement node)
            { AddObject(node.ProcedureReference?.Name, DisclosedKind.Procedure); InBody(() => base.ExplicitVisit(node), node.ProcedureReference?.Name, node.Parameters); }
            public override void ExplicitVisit(AlterProcedureStatement node)
            { AddObject(node.ProcedureReference?.Name, DisclosedKind.Procedure); InBody(() => base.ExplicitVisit(node), node.ProcedureReference?.Name, node.Parameters); }
            public override void ExplicitVisit(CreateOrAlterProcedureStatement node)
            { AddObject(node.ProcedureReference?.Name, DisclosedKind.Procedure); InBody(() => base.ExplicitVisit(node), node.ProcedureReference?.Name, node.Parameters); }
            public override void ExplicitVisit(CreateFunctionStatement node)
            { AddObject(node.Name, DisclosedKind.Function); InBody(() => base.ExplicitVisit(node), null, null); }
            public override void ExplicitVisit(AlterFunctionStatement node)
            { AddObject(node.Name, DisclosedKind.Function); InBody(() => base.ExplicitVisit(node), null, null); }
            public override void ExplicitVisit(CreateOrAlterFunctionStatement node)
            { AddObject(node.Name, DisclosedKind.Function); InBody(() => base.ExplicitVisit(node), null, null); }
            public override void ExplicitVisit(CreateTriggerStatement node) => InBody(() => base.ExplicitVisit(node), null, null);
            public override void ExplicitVisit(CreateViewStatement node) { AddObject(node.SchemaObjectName, DisclosedKind.View); base.ExplicitVisit(node); }
            public override void ExplicitVisit(AlterViewStatement node) { AddObject(node.SchemaObjectName, DisclosedKind.View); base.ExplicitVisit(node); }
            public override void ExplicitVisit(CreateOrAlterViewStatement node) { AddObject(node.SchemaObjectName, DisclosedKind.View); base.ExplicitVisit(node); }
            public override void ExplicitVisit(CreateTableStatement node) { AddObject(node.SchemaObjectName, DisclosedKind.Table); base.ExplicitVisit(node); }
            public override void ExplicitVisit(CreateTypeTableStatement node) { AddObject(node.Name, DisclosedKind.Type); base.ExplicitVisit(node); }
            public override void ExplicitVisit(CreateTypeUddtStatement node) { AddObject(node.Name, DisclosedKind.Type); base.ExplicitVisit(node); }

            public override void ExplicitVisit(IfStatement node)
            {
                node.Predicate?.Accept(this);
                var text = node.Predicate is null ? "?" : TextOf(node.Predicate);
                var resolved = Resolve(node.Predicate, out var by);
                _conditions.Push((text, resolved == false, resolved == false ? by : null));
                node.ThenStatement?.Accept(this);
                _conditions.Pop();
                if (node.ElseStatement is not null)
                {
                    // An Else branch is never resolved: it stays active ("may").
                    _conditions.Push(($"NOT ({text})", false, null));
                    node.ElseStatement.Accept(this);
                    _conditions.Pop();
                }
            }

            /// <summary>True/false only for exactly <c>@P = &lt;integer literal&gt;</c> on a parameter of the enclosing
            /// procedure, whose effective value is a literal (the EXEC line's named argument, else the declared default).</summary>
            private bool? Resolve(BooleanExpression? predicate, out (string, int, int)? by)
            {
                by = null;
                var p = predicate;
                while (p is BooleanParenthesisExpression paren) p = paren.Expression;
                if (p is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } cmp) return null;
                if (cmp.FirstExpression is not VariableReference var || cmp.SecondExpression is not IntegerLiteral lit) return null;
                if (!int.TryParse(lit.Value, out var want)) return null;
                if (_procName is null || !_procParams.TryGetValue(var.Name, out var declaredDefault)) return null;
                int? effective = null;
                if (string.Equals(_exec.Procedure, _procName, StringComparison.OrdinalIgnoreCase)
                    && _exec.Named.TryGetValue(var.Name, out var given))
                    effective = given;
                else
                    effective = declaredDefault;
                if (effective is null) return null;
                by = (var.Name, want, effective.Value);
                return effective.Value == want;
            }

            public override void ExplicitVisit(ExecuteStatement node)
            {
                var name = LastIdentifier(node);
                var args = (node.ExecuteSpecification?.ExecutableEntity as ExecutableProcedureReference)?.Parameters;
                if (name is not null && args is not null)
                {
                    if (string.Equals(name, "sp_configure", StringComparison.OrdinalIgnoreCase)
                        && args.Count > 0 && args[0].ParameterValue is StringLiteral opt)
                    {
                        int? value = args.Count > 1 && args[1].ParameterValue is IntegerLiteral il && int.TryParse(il.Value, out var iv) ? iv : null;
                        var frames = _conditions.Reverse().ToList();
                        var condition = frames.Count == 0 ? null : string.Join(" AND ", frames.Select(f => f.Text));
                        var inactive = frames.FirstOrDefault(f => f.ResolvedFalse);
                        Changes.Add(new SettingChange(opt.Value, value, condition, ActiveForExecLine: !frames.Any(f => f.ResolvedFalse))
                        {
                            InactiveBy = inactive.ResolvedFalse ? inactive.By : null,
                        });
                    }
                    else if (string.Equals(name, "sp_OACreate", StringComparison.OrdinalIgnoreCase)
                             && args.Count > 0 && args[0].ParameterValue is StringLiteral progid
                             && progid.Value.Contains("HTTP", StringComparison.OrdinalIgnoreCase))
                    {
                        HttpProgIds.Add(progid.Value);
                    }
                    else if (string.Equals(name, "sp_OAMethod", StringComparison.OrdinalIgnoreCase)
                             && args.Count > 1 && args[1].ParameterValue is StringLiteral method
                             && string.Equals(method.Value, "open", StringComparison.OrdinalIgnoreCase))
                    {
                        OpensUrl = true;
                    }
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(StringLiteral node)
            {
                if (UrlLiteral.IsMatch(node.Value ?? "")) Urls.Add(node.Value!);
                base.ExplicitVisit(node);
            }
        }
    }
}
