/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Shared plumbing for the Server Configuration script censuses (lane server-config-apply-record,
/// 2026-09-29). Every census here reads STRUCTURE: the shipped script is split with the runner's own
/// splitter (<see cref="SqlGoBatchSplitter.Split"/>), each batch is parsed with ScriptDom's
/// <see cref="TSql160Parser"/>, and the censuses walk the syntax tree. None of them scans characters,
/// except where a census says in its own comment that it is a tripwire.
///
/// <para>The shipped script is absent from a community test build (ConfigScripts\** is
/// Content-Removed there), so <see cref="TryLoadShippedScript"/> returns false and every census that
/// uses it returns early. A community run of these censuses is therefore NOT evidence: they prove
/// something only in the full profile.</para>
/// </summary>
internal static partial class ServerConfigScriptCensus
{
    internal sealed record Batch(int Number, string Text, TSqlFragment Fragment, IList<ParseError> Errors);

    /// <summary>The whole script as ONE parse (ScriptDom splits on GO itself). Used where a census is
    /// about the script as a whole rather than about one batch.</summary>
    internal static TSqlFragment ParseWhole(string sql, out IList<ParseError> errors) =>
        new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out errors);

    internal static string? ProcName(ExecuteStatement node) =>
        node.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference pr
            ? pr.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value
            : null;

    internal static IList<ExecuteParameter> Params(ExecuteStatement node) =>
        node.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference pr
            ? pr.Parameters
            : new List<ExecuteParameter>();

    internal static ScalarExpression? Param(ExecuteStatement node, string name) =>
        Params(node).FirstOrDefault(p =>
            string.Equals(p.Variable?.Name, name, StringComparison.OrdinalIgnoreCase))?.ParameterValue;

    internal static string? StringValue(ScalarExpression? e) => (e as StringLiteral)?.Value;

    internal static string Text(string source, TSqlFragment f) =>
        source.Substring(f.StartOffset, f.FragmentLength);

    /// <summary>True when the fragment contains a node of type <typeparamref name="T"/> matching the test.</summary>
    internal static bool Contains<T>(TSqlFragment? f, Func<T, bool>? test = null) where T : TSqlFragment
    {
        if (f is null) return false;
        var v = new FindVisitor<T>(test);
        f.Accept(v);
        return v.Found;
    }

    internal static bool ReadsColumn(TSqlFragment? f, string column) =>
        Contains<ColumnReferenceExpression>(f, c =>
            c.MultiPartIdentifier?.Identifiers.Count > 0
            && string.Equals(c.MultiPartIdentifier.Identifiers[^1].Value, column, StringComparison.OrdinalIgnoreCase));

    internal static bool ReadsTable(TSqlFragment? f, string table) =>
        Contains<NamedTableReference>(f, t =>
            string.Equals(t.SchemaObject?.BaseIdentifier?.Value, table, StringComparison.OrdinalIgnoreCase));

    internal static bool ReadsVariable(TSqlFragment? f, string variable) =>
        Contains<VariableReference>(f, v => string.Equals(v.Name, variable, StringComparison.OrdinalIgnoreCase));

    private sealed class FindVisitor<T> : TSqlFragmentVisitor where T : TSqlFragment
    {
        private readonly Func<T, bool>? _test;
        public bool Found;
        public FindVisitor(Func<T, bool>? test) => _test = test;
        public override void Visit(TSqlFragment node)
        {
            if (!Found && node is T t && (_test is null || _test(t))) Found = true;
        }
    }

    /// <summary>One enclosing IF on the path to a statement, and which branch the statement is in.</summary>
    internal sealed record IfFrame(IfStatement If, bool InThen);

    /// <summary>
    /// A visitor that knows, at every node, how many TRY blocks it sits inside (the TRY part only, not
    /// the CATCH) and which IF statements (and which branch of each) enclose it. The censuses subclass
    /// it and look at EXEC statements.
    /// </summary>
    internal abstract class PathVisitor : TSqlFragmentVisitor
    {
        protected int TryDepth;
        protected readonly List<IfFrame> Ifs = new();

        public override void ExplicitVisit(TryCatchStatement node)
        {
            TryDepth++;
            node.TryStatements?.Accept(this);
            TryDepth--;
            node.CatchStatements?.Accept(this);
        }

        public override void ExplicitVisit(IfStatement node)
        {
            node.Predicate?.Accept(this);
            Ifs.Add(new IfFrame(node, true));
            node.ThenStatement?.Accept(this);
            Ifs[^1] = new IfFrame(node, false);
            node.ElseStatement?.Accept(this);
            Ifs.RemoveAt(Ifs.Count - 1);
        }
    }
}
