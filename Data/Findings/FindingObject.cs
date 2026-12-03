/* In the name of God, the Merciful, the Compassionate */

// ── A FINDING IS A ROW PER OBJECT (lane framework-m1-finding-contract-rows-per-object, 2026-10-14) ─────────
//
// INVARIANT. Every FAIL/WARN-capable finding carries one entry per offending object: (a) the object's identity,
// (b) the measured value, (c) the reason. This type IS that entry, and its constructor is the guarantee: an entry
// with no identity (db, schema and object all empty), no kind or no reason cannot exist. Guard:
// FindingObjectContractTests.A_finding_object_cannot_be_built_without_identity_kind_or_reason.
// The wire form is the corpus's `offenders` column, v1 (corpus-v2/finding-contract.json; the app's test-data copy
// Tests/SQLTriage.Tests/Contracts/finding-contract.json is pinned by FindingObjectContractTests). The only reader
// is OffenderContract; FindingRows fills CheckResult.Offenders from it, NOT gated by edition (ruling R9: a plain
// row states the facts the community-visible message already states; fix STEPS stay gated).

#nullable enable

using System;
using System.Linq;
using System.Text.Json.Serialization;

namespace SQLTriage.Data.Findings;

/// <summary>
/// One offending object of a finding: who (<see cref="Database"/>, <see cref="Schema"/>, <see cref="Object"/>, each
/// empty when it does not apply, never all three), what kind of thing it is (<see cref="Kind"/>, from the contract's
/// closed list), the measured value as sent (<see cref="Measure"/>, invariant culture, with an optional
/// <see cref="Unit"/>) and why it offends (<see cref="Reason"/>, one clause).
/// A sealed class with get-only properties and ONE constructor that validates, so no other path can make one; the
/// constructor is public so a persisted run (QuickCheckResultStore, System.Text.Json) reads back.
/// </summary>
public sealed class FindingObject
{
    [JsonConstructor]
    public FindingObject(string database, string schema, string @object, string kind, string measure, string? unit, string reason)
    {
        Database = database ?? "";
        Schema = schema ?? "";
        Object = @object ?? "";
        if (string.IsNullOrWhiteSpace(Database) && string.IsNullOrWhiteSpace(Schema) && string.IsNullOrWhiteSpace(Object))
            throw new FindingObjectRefusedException("the offender has no identity: db, schema and object are all empty");
        if (string.IsNullOrWhiteSpace(kind)) throw new FindingObjectRefusedException("the offender's kind is empty");
        if (measure is null) throw new FindingObjectRefusedException("the offender has no measure");
        if (string.IsNullOrWhiteSpace(reason)) throw new FindingObjectRefusedException("the offender's reason is empty");
        Kind = kind;
        Measure = measure;
        Unit = string.IsNullOrWhiteSpace(unit) ? null : unit;
        Reason = reason;
    }

    public string Database { get; }
    public string Schema { get; }
    public string Object { get; }
    public string Kind { get; }
    public string Measure { get; }
    public string? Unit { get; }
    public string Reason { get; }

    /// <summary>db.schema.object, the parts that apply.</summary>
    [JsonIgnore]
    public string Label => string.Join(".", new[] { Database, Schema, Object }.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <summary>"identity · measure unit · reason", the plain row every surface renders.</summary>
    public override string ToString() =>
        $"{Label} · {Measure}{(Unit is null ? "" : " " + Unit)} · {Reason}";
}

/// <summary>
/// The constructor's refusal: which part of the row contract a would-be <see cref="FindingObject"/> broke.
/// INV-AUTH (lane handled-exception-text-in-results-and-api, build round 3, 2026-10-27): until this round it was a plain
/// <see cref="ArgumentException"/>, and OffenderContract's v1 row reader composed it into the house sentence, so an
/// unreadable row no longer said why. It is an ArgumentException still (every catch of that type still catches it), and
/// it is registered in <see cref="Services.SafeErrorText.AuthoredRefusals"/>: every construction passes a literal
/// (<c>AuthoredRefusalCensusTests</c>), so it carries no value read from the row. <c>FindingRowsTests</c>
/// (An_unreadable_v1_row_says_why) pins the reason through the reader.
/// </summary>
public sealed class FindingObjectRefusedException : ArgumentException
{
    /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
    public FindingObjectRefusedException(string message) : base(message) { }
}
