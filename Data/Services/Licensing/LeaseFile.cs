/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services.Licensing.Crypto;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>What a verified lease says about its licence.</summary>
public enum LeaseStatus { Active, Revoked }

/// <summary>
/// One instance a v2 lease covers (lane bundle-licence-seats, M3 stage 3a): its fingerprint (InstanceFingerprint.Hash,
/// 64 lower-case hex) and the label the client ticked it under in the licence request.
/// </summary>
public sealed record LeaseCoveredInstance(string Fingerprint, string Label);

/// <summary>
/// One VERIFIED and VALID lease (schema <see cref="LeaseFileReader.Schema"/> or <see cref="LeaseFileReader.SchemaV2"/>).
/// Only <see cref="LeaseFileReader"/> makes one, and only after the envelope's signature verified with kind
/// <see cref="BundleKind.Lease"/> and every INV-L3 rule held. <see cref="CoveredInstances"/> is the v2 lease's signed
/// covered list (sorted by fingerprint, 1..500) and null for a v1 lease; <see cref="InstallHost"/> is the v2 lease's
/// optional install host. In stage 3a NOTHING reads either to decide (R3: a v1 lease and a v2 lease grant the same).
/// </summary>
public sealed record LeaseFile(
    string Path,
    string LicenseId,
    string Customer,
    LeaseStatus Status,
    DateTime IssuedUtc,
    DateTime NotAfterUtc,
    int GraceHours,
    bool ResetClockMark,
    string KeyIdHex,
    IReadOnlyList<LeaseCoveredInstance>? CoveredInstances = null,
    string? InstallHost = null)
{
    /// <summary>The instant Full stops: <see cref="NotAfterUtc"/> plus the signed grace.</summary>
    public DateTime StopsUtc => NotAfterUtc.AddHours(GraceHours);
}

/// <summary>One <c>*.lease</c> file and what reading it gave: a valid lease, or the reason it is invalid. The sha256 is
/// of the file's bytes, for the recheck's "did anything change" fingerprint (INV-L7). <see cref="Envelope"/> is the
/// signed bytes of a VALID lease (null otherwise), which the licence clock store caches (INV-L10, CachedLease).</summary>
public sealed record LeaseReadResult(string Path, LeaseFile? Lease, string? InvalidReason, string Sha256Hex,
    byte[]? Envelope = null)
{
    public bool IsValid => Lease is not null;
}

/// <summary>The lease JSON's fields as raw values, read before any rule is applied. The two date fields are read ONLY
/// through ManifestDate.Read (ManifestExpiryReadCensusTests covers <see cref="IssuedUtc"/> and
/// <see cref="NotAfterUtc"/>).</summary>
internal sealed class LeaseDocument
{
    public string? Schema { get; init; }
    public string? LicenseId { get; init; }
    public string? Customer { get; init; }
    public string? Status { get; init; }
    public string? IssuedUtc { get; init; }
    public string? NotAfterUtc { get; init; }
    public int? GraceHours { get; init; }
    public bool? ResetClockMark { get; init; }

    /// <summary>v2 only (null for v1): the covered list as read, before the v2 rules (count, hex, order) are applied.</summary>
    public IReadOnlyList<LeaseCoveredInstance>? CoveredInstances { get; init; }

    /// <summary>v2 only: the optional installHost as read (null when absent).</summary>
    public string? InstallHost { get; init; }
}

/// <summary>
/// INV-L3 (lane licence-leases-and-revocation): reads, VERIFIES, then parses lease files. A lease is the inner bytes of
/// a signed envelope of kind <see cref="BundleKind.Lease"/>; nothing is parsed until the signature over those exact
/// bytes verified (BundleEnvelope.TryOpenVerified with the Lease kind, so a Full or Free envelope is refused).
/// <para>JSON rules, every one fail-closed (an invalid lease never grants): a single object; exactly the eight fields
/// schema, licenseId, customer, status, issuedUtc, notAfterUtc, graceHours, resetClockMark, each once and with its own
/// JSON type; <c>schema</c> = <see cref="Schema"/>; licenseId and customer not blank; status <c>active</c> or
/// <c>revoked</c>; both dates ISO-8601 UTC with a trailing Z, read through ManifestDate.Read; graceHours 0..
/// <see cref="MaxGraceHours"/>; notAfterUtc later than issuedUtc. Guard: LeaseFileReaderTests.</para>
/// <para>v2 (lane bundle-licence-seats, M3 stage 3a; the corpus mint's LeaseJson.TryValidate holds the same rules): schema
/// <see cref="SchemaV2"/> is the eight fields plus <c>coveredInstances</c> and an optional <c>installHost</c>, and nothing
/// else. The list holds <see cref="MinCovered"/>..<see cref="MaxCovered"/> objects of exactly <c>fingerprint</c> (64
/// lower-case hex) and <c>label</c> (1..<see cref="MaxLabelLength"/> characters, not blank), sorted by fingerprint
/// (ordinal) with no fingerprint twice; installHost, when present, is 1..<see cref="MaxInstallHostLength"/> characters and
/// not blank. Any other shape is invalid with a reason. Guards: LeaseFileReaderV2Tests, LeaseSigVectorV2Tests.</para>
/// </summary>
public static class LeaseFileReader
{
    public const string Schema = "sqltriage-lease-v1";
    public const string SchemaV2 = "sqltriage-lease-v2";
    public const string Extension = ".lease";
    public const int MaxGraceHours = 720;
    public const int MinCovered = 1;
    public const int MaxCovered = 500;
    public const int MaxLabelLength = 128;
    public const int MaxInstallHostLength = 255;

    /// <summary>A v1 lease is a few hundred bytes; a v2 lease at its 500-entry ceiling is ~110 KB with plain labels and
    /// up to ~440 KB with escaped ones. Anything over this is not a lease and is not read whole (raised from 64 KB by
    /// lane bundle-licence-seats so a full v2 list reads).</summary>
    public const long MaxLeaseFileBytes = 1024 * 1024;

    private static readonly string[] Fields =
        { "schema", "licenseId", "customer", "status", "issuedUtc", "notAfterUtc", "graceHours", "resetClockMark" };

    // v2: the v1 fields, the list, the optional host. installHost is the one optional field.
    private static readonly string[] FieldsV2 = Fields.Concat(new[] { "coveredInstances", "installHost" }).ToArray();
    private const string OptionalV2 = "installHost";
    private static readonly string[] EntryFields = { "fingerprint", "label" };
    private static readonly Regex FingerprintHex = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    /// <summary>Every <c>*.lease</c> directly in <paramref name="directory"/> (non-recursive), ordered by name, each
    /// verified and parsed. A folder that cannot be listed gives no leases (deny, never grant).</summary>
    public static IReadOnlyList<LeaseReadResult> ReadFolder(string directory, IReadOnlyList<BundleSigningKey>? keys)
    {
        string[] paths;
        try
        {
            paths = Directory.GetFiles(directory, "*" + Extension, SearchOption.TopDirectoryOnly)
                // The pattern alone is not trusted to mean "ends with .lease" (8.3 names): filter on the full name.
                .Where(p => p.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<LeaseReadResult>();
        }

        var results = new List<LeaseReadResult>(paths.Length);
        foreach (var path in paths)
        {
            byte[] bytes;
            try
            {
                var info = new FileInfo(path);
                if (info.Length > MaxLeaseFileBytes)
                {
                    results.Add(new LeaseReadResult(path, null, "the file is too large to be a lease", string.Empty));
                    continue;
                }
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception)
            {
                results.Add(new LeaseReadResult(path, null, "the file could not be read", string.Empty));
                continue;
            }
            results.Add(Read(path, bytes, keys));
        }
        return results;
    }

    /// <summary>Verifies <paramref name="file"/> as a Lease envelope, then parses and validates its inner JSON.</summary>
    public static LeaseReadResult Read(string path, byte[] file, IReadOnlyList<BundleSigningKey>? keys)
    {
        var sha = file is null ? string.Empty : Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        if (file is null) return new LeaseReadResult(path, null, "the file is empty", sha);

        // ORIGIN FIRST: nothing is parsed until the vendor signature over these exact bytes verified as a LEASE.
        if (!BundleEnvelope.TryOpenVerified(file, BundleKind.Lease, keys, out var env, out var why))
            return new LeaseReadResult(path, null, "it was not used because " + BundleRefusalWording.Because(why), sha);

        var doc = ParseDocument(env!.Inner, out var parseWhy);
        if (doc is null) return new LeaseReadResult(path, null, parseWhy, sha);

        var lease = Validate(path, doc, env.KeyIdHex, out var ruleWhy);
        return lease is null
            ? new LeaseReadResult(path, null, ruleWhy, sha)
            : new LeaseReadResult(path, lease, null, sha, file);
    }

    /// <summary>The structural half: one object, exactly the eight fields, each once, each with its JSON type.</summary>
    internal static LeaseDocument? ParseDocument(byte[] json, out string? why)
    {
        why = null;
        try
        {
            using var d = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 4,
            });
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { why = "the lease is not a JSON object"; return null; }

            // The schema picks the closed field list (v2 adds the list and the optional host). Any other schema is read
            // against v1's list and refused by Validate's schema rule.
            bool v2 = root.TryGetProperty("schema", out var sch) && sch.ValueKind == JsonValueKind.String
                      && string.Equals(sch.GetString(), SchemaV2, StringComparison.Ordinal);
            var fields = v2 ? FieldsV2 : Fields;
            var seen = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var p in root.EnumerateObject())
            {
                if (Array.IndexOf(fields, p.Name) < 0) { why = $"the lease has an unknown field '{p.Name}'"; return null; }
                if (!seen.TryAdd(p.Name, p.Value)) { why = $"the lease names '{p.Name}' twice"; return null; }
            }
            foreach (var f in fields)
                if (!seen.ContainsKey(f) && !(v2 && f == OptionalV2)) { why = $"the lease has no '{f}'"; return null; }

            string? Str(string n) => seen[n].ValueKind == JsonValueKind.String ? seen[n].GetString() : null;
            foreach (var n in new[] { "schema", "licenseId", "customer", "status", "issuedUtc", "notAfterUtc" })
                if (seen[n].ValueKind != JsonValueKind.String) { why = $"the lease's '{n}' is not a string"; return null; }
            if (seen["graceHours"].ValueKind != JsonValueKind.Number || !seen["graceHours"].TryGetInt32(out var grace))
            { why = "the lease's 'graceHours' is not a whole number"; return null; }
            var reset = seen["resetClockMark"].ValueKind switch
            {
                JsonValueKind.True => (bool?)true,
                JsonValueKind.False => false,
                _ => null,
            };
            if (reset is null) { why = "the lease's 'resetClockMark' is not true or false"; return null; }

            List<LeaseCoveredInstance>? covered = null;
            string? installHost = null;
            if (v2)
            {
                var list = seen["coveredInstances"];
                if (list.ValueKind != JsonValueKind.Array) { why = "the lease's 'coveredInstances' is not an array"; return null; }
                covered = new List<LeaseCoveredInstance>();
                int i = 0;
                foreach (var e in list.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) { why = $"the lease's coveredInstances[{i}] is not an object"; return null; }
                    var entry = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var p in e.EnumerateObject())
                    {
                        if (Array.IndexOf(EntryFields, p.Name) < 0) { why = $"the lease's coveredInstances[{i}] has an unknown field '{p.Name}'"; return null; }
                        if (!entry.TryAdd(p.Name, p.Value)) { why = $"the lease's coveredInstances[{i}] names '{p.Name}' twice"; return null; }
                    }
                    foreach (var f in EntryFields)
                        if (!entry.TryGetValue(f, out var v) || v.ValueKind != JsonValueKind.String)
                        { why = $"the lease's coveredInstances[{i}] has no string '{f}'"; return null; }
                    covered.Add(new LeaseCoveredInstance(entry["fingerprint"].GetString()!, entry["label"].GetString()!));
                    i++;
                }
                if (seen.TryGetValue(OptionalV2, out var host))
                {
                    if (host.ValueKind != JsonValueKind.String) { why = "the lease's 'installHost' is not a string"; return null; }
                    installHost = host.GetString();
                }
            }

            return new LeaseDocument
            {
                Schema = Str("schema"),
                LicenseId = Str("licenseId"),
                Customer = Str("customer"),
                Status = Str("status"),
                IssuedUtc = Str("issuedUtc"),
                NotAfterUtc = Str("notAfterUtc"),
                GraceHours = grace,
                ResetClockMark = reset,
                CoveredInstances = covered,
                InstallHost = installHost,
            };
        }
        catch (Exception)
        {
            why = "the lease is not valid JSON";
            return null;
        }
    }

    /// <summary>The rules half. Dates go through ManifestDate.Read (the ONE manifest-date reader) and must also carry
    /// the ISO-8601 'T' and trailing 'Z' a mint writes, so a locale-shaped date is not accepted.</summary>
    internal static LeaseFile? Validate(string path, LeaseDocument doc, string keyIdHex, out string? why)
    {
        why = null;
        bool v2 = string.Equals(doc.Schema, SchemaV2, StringComparison.Ordinal);
        if (!v2 && !string.Equals(doc.Schema, Schema, StringComparison.Ordinal)) { why = $"the lease schema is not {Schema} or {SchemaV2}"; return null; }
        if (string.IsNullOrWhiteSpace(doc.LicenseId)) { why = "the lease names no licence id"; return null; }
        if (string.IsNullOrWhiteSpace(doc.Customer)) { why = "the lease names no customer"; return null; }

        LeaseStatus status;
        if (string.Equals(doc.Status, "active", StringComparison.Ordinal)) status = LeaseStatus.Active;
        else if (string.Equals(doc.Status, "revoked", StringComparison.Ordinal)) status = LeaseStatus.Revoked;
        else { why = "the lease status is not active or revoked"; return null; }

        var issuedRaw = doc.IssuedUtc;
        var issued = ManifestDate.Read(issuedRaw);
        if (issued.Kind != ManifestDateKind.Parsed || !IsoZ(issuedRaw)) { why = "the lease issuedUtc is not an ISO-8601 UTC date"; return null; }
        var notAfterRaw = doc.NotAfterUtc;
        var notAfter = ManifestDate.Read(notAfterRaw);
        if (notAfter.Kind != ManifestDateKind.Parsed || !IsoZ(notAfterRaw)) { why = "the lease notAfterUtc is not an ISO-8601 UTC date"; return null; }

        // The mint (corpus LeaseJson.TryValidate, sign-lease) refuses a revoked lease that also resets the clock: the
        // reader agrees, so a hand-made one is invalid rather than a reset that also revokes.
        if (status == LeaseStatus.Revoked && doc.ResetClockMark == true)
        { why = "a revoked lease cannot reset the licence clock"; return null; }

        if (doc.GraceHours is not { } grace || grace < 0 || grace > MaxGraceHours)
        { why = $"the lease graceHours is outside 0..{MaxGraceHours}"; return null; }
        if (notAfter.Utc!.Value <= issued.Utc!.Value) { why = "the lease ends before it was issued"; return null; }

        IReadOnlyList<LeaseCoveredInstance>? covered = null;
        if (v2)
        {
            if (!ValidateCovered(doc.CoveredInstances, out why)) return null;
            if (doc.InstallHost is { } h && (h.Length > MaxInstallHostLength || string.IsNullOrWhiteSpace(h)))
            { why = $"the lease installHost is not 1..{MaxInstallHostLength} characters"; return null; }
            covered = doc.CoveredInstances!.ToList().AsReadOnly();
        }
        else if (doc.CoveredInstances is not null) { why = "a v1 lease cannot carry a covered list"; return null; }

        return new LeaseFile(path, doc.LicenseId!, doc.Customer!, status,
            DateTime.SpecifyKind(issued.Utc.Value, DateTimeKind.Utc), DateTime.SpecifyKind(notAfter.Utc.Value, DateTimeKind.Utc),
            grace, doc.ResetClockMark == true, keyIdHex, covered, v2 ? doc.InstallHost : null);
    }

    /// <summary>The v2 list rules: 1..500 entries, fingerprint 64 lower-case hex, label 1..128 and not blank, sorted by
    /// fingerprint (ordinal), no fingerprint twice. The corpus mint (LeaseJson.TryValidateV2) applies the same rules.</summary>
    internal static bool ValidateCovered(IReadOnlyList<LeaseCoveredInstance>? covered, out string? why)
    {
        why = null;
        if (covered is null) { why = "the lease has no covered list"; return false; }
        if (covered.Count < MinCovered || covered.Count > MaxCovered)
        { why = $"the lease covers {covered.Count} instances, outside {MinCovered}..{MaxCovered}"; return false; }
        string? previous = null;
        for (int i = 0; i < covered.Count; i++)
        {
            var c = covered[i];
            if (c.Fingerprint is null || !FingerprintHex.IsMatch(c.Fingerprint))
            { why = $"the lease's coveredInstances[{i}] fingerprint is not 64 lower-case hex characters"; return false; }
            if (c.Label is null || c.Label.Length < 1 || c.Label.Length > MaxLabelLength || string.IsNullOrWhiteSpace(c.Label))
            { why = $"the lease's coveredInstances[{i}] label is not 1..{MaxLabelLength} characters"; return false; }
            if (previous is not null)
            {
                int order = string.CompareOrdinal(previous, c.Fingerprint);
                if (order == 0) { why = $"the lease covers fingerprint {c.Fingerprint} twice"; return false; }
                if (order > 0) { why = "the lease's covered list is not sorted by fingerprint"; return false; }
            }
            previous = c.Fingerprint;
        }
        return true;
    }

    private static bool IsoZ(string? s) =>
        s is { Length: >= 20 } && s[4] == '-' && s[7] == '-' && s[10] == 'T' && s.EndsWith('Z');
}
