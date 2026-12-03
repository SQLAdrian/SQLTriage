/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>One instance the operator ticked for the licence request: its label and its probed fingerprint.</summary>
public sealed record LicenceRequestInstance(string Label, string Fingerprint);

/// <summary>
/// M3 stage 3a (lane bundle-licence-seats): the client's licence REQUEST file, schema <see cref="Schema"/>. The licence
/// card's request panel (Components/Shared/LicenceRequestPanel.razor) builds it from the instances the operator ticks
/// (label + InstanceFingerprintProbe fingerprint) and hands it to the browser as a DOWNLOAD (never a server-side path).
/// SQLDBA's mint reads it with corpus <c>sign-lease --covered-file</c> (corpus LicenceRequestJson, the same closed field
/// list) and signs the list into a v2 lease. The request is not signed and decides nothing in the app.
/// <para>Fields, in order: schema, company (typed), adDomain (the COMPUTER's domain, <see cref="ComputerDomain"/>, empty on
/// a workgroup), installHost (this machine's name), createdUtc (yyyy-MM-ddTHH:mm:ssZ), appBuild, instances (sorted by
/// fingerprint, one entry per fingerprint). Guard: LicenceRequestFileTests, which holds
/// Tests/SQLTriage.Tests/Licensing/Fixtures/licence-request-v1-sample.json in step with the corpus copy that
/// SignLeaseCoveredFileTests reads.</para>
/// </summary>
public static class LicenceRequestFile
{
    public const string Schema = "sqltriage-licence-request-v1";
    public const int MaxInstances = 500;
    public const int MaxLabelLength = 128;
    public const int MaxCompanyLength = 200;

    /// <summary>THE request rule: the operator-facing reason the input cannot make a valid request (no company, no instance,
    /// more than 500, a bad fingerprint), or null when it can. <see cref="Build"/> refuses on exactly this; the licence card
    /// shows it BEFORE building, so no component reads an exception's text (ComponentExceptionTextCensusTests).</summary>
    public static string? Refusal(string? company, IEnumerable<LicenceRequestInstance>? instances)
    {
        var c = (company ?? "").Trim();
        if (c.Length == 0 || c.Length > MaxCompanyLength) return LicenceRequestCopy.CompanyNeeded;
        var list = Canonical(instances ?? Array.Empty<LicenceRequestInstance>());
        if (list.Count == 0) return LicenceRequestCopy.NothingTicked;
        if (list.Count > MaxInstances) return LicenceRequestCopy.TooMany(MaxInstances);
        foreach (var i in list)
            if (!IsFingerprint(i.Fingerprint)) return LicenceRequestCopy.BadFingerprint(i.Label);
        return null;
    }

    /// <summary>Builds the request JSON (indented, UTF-8 text). Throws ArgumentException carrying <see cref="Refusal"/>'s
    /// reason when the input cannot make a valid request.</summary>
    public static string Build(string company, string adDomain, string installHost, DateTime createdUtc, string appBuild,
        IEnumerable<LicenceRequestInstance> instances)
    {
        var refusal = Refusal(company, instances);
        if (refusal is not null) throw new ArgumentException(refusal);
        company = (company ?? "").Trim();
        var list = Canonical(instances);

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", Schema);
            w.WriteString("company", company);
            w.WriteString("adDomain", (adDomain ?? "").Trim());
            w.WriteString("installHost", (installHost ?? "").Trim());
            w.WriteString("createdUtc", DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc).ToUniversalTime()
                .ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
            w.WriteString("appBuild", (appBuild ?? "").Trim());
            w.WriteStartArray("instances");
            foreach (var i in list)
            {
                w.WriteStartObject();
                w.WriteString("label", i.Label);
                w.WriteString("fingerprint", i.Fingerprint);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Labels trimmed and cut to 128 characters, fingerprints lower-cased, sorted by fingerprint (ordinal), one
    /// entry per fingerprint (the first label kept): the same canonical list corpus LeaseJson.Canonical signs.</summary>
    public static IReadOnlyList<LicenceRequestInstance> Canonical(IEnumerable<LicenceRequestInstance>? instances)
    {
        var seen = new Dictionary<string, LicenceRequestInstance>(StringComparer.Ordinal);
        foreach (var i in instances ?? Array.Empty<LicenceRequestInstance>())
        {
            var fp = (i.Fingerprint ?? "").Trim().ToLowerInvariant();
            var label = (i.Label ?? "").Trim();
            if (label.Length > MaxLabelLength) label = label[..MaxLabelLength];
            if (label.Length == 0) label = fp.Length >= 12 ? fp[..12] : fp;
            if (!seen.ContainsKey(fp)) seen[fp] = new LicenceRequestInstance(label, fp);
        }
        return seen.Values.OrderBy(i => i.Fingerprint, StringComparer.Ordinal).ToList();
    }

    /// <summary>64 lower-case hex characters, the shape of InstanceFingerprint.Hash.</summary>
    public static bool IsFingerprint(string? s) =>
        s is { Length: 64 } && s.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

    /// <summary>The download's file name: sqltriage-licence-request-&lt;host&gt;-&lt;yyyyMMdd-HHmmss&gt;.json, the host
    /// reduced to letters, digits and hyphens.</summary>
    public static string FileName(string installHost, DateTime createdUtc)
    {
        var host = new string((installHost ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
        if (host.Length == 0) host = "host";
        // K2 (MachineReadDateFormatCensusTests): a file name is machine-read, so its stamp never follows the UI culture's calendar.
        var stamp = createdUtc.ToUniversalTime().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        return $"sqltriage-licence-request-{host}-{stamp}.json";
    }

    /// <summary>The COMPUTER's AD domain (IPGlobalProperties.DomainName); empty on a workgroup or on any fault. In the
    /// service this is the machine's domain whatever account the service runs as.</summary>
    public static string ComputerDomain()
    {
        try { return IPGlobalProperties.GetIPGlobalProperties().DomainName ?? ""; }
        catch (Exception) { return ""; }
    }
}

/// <summary>
/// Every operator-facing string of the licence request, in ONE place. Button, Help and Downloaded are Adrian's approved lines
/// </summary>
public static class LicenceRequestCopy
{
    public const string Heading = "Licence request";
    public const string Help = SQLTriage.Data.Services.Editions.EditionCopy.LicenceRequestHelp;
    public const string CompanyLabel = "Company name";
    public const string Button = SQLTriage.Data.Services.Editions.EditionCopy.LicenceRequestButton;
    public const string IdentifyButton = "Identify instances";
    public const string Working = "Working...";
    public const string CompanyNeeded = "Type your company name first.";
    public const string NothingTicked = "Tick at least one instance that SQLTriage could identify.";
    public const string Downloaded = SQLTriage.Data.Services.Editions.EditionCopy.LicenceRequestDownloaded;
    public const string Failed = "The licence request could not be made.";
    public const string NotIdentified = "could not be identified";
    public static string TooMany(int max) => $"A request can name at most {max} instances.";
    public static string BadFingerprint(string label) => $"{label} has no valid identity.";
}
