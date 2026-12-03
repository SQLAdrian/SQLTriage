/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core.Pipeline;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;

namespace SQLTriage.Tests;

/// <summary>
/// Shared rig for the lane service-first-U6 tests (the SQLDBA.ORG default drop). Every token here is SYNTHETIC: its
/// <c>sig</c> is a short filler that no secret scan matches and no storage account accepts. Every marker-mode upload
/// in these tests goes through <see cref="RecordingHandler"/> via the product's transport seam, so no request leaves
/// the box.
/// </summary>
internal static class SqldbaUploadTestKit
{
    /// <summary>A short synthetic signature: under the 40-character SAS shape, so no secret gate matches it.</summary>
    internal const string FakeSig = "FAKEsigU6x0000";

    internal static string Token(string si, string? sp = "c", string extra = "") =>
        "sv=2024-11-04&si=" + si + "&sr=c" + (sp is null ? "" : "&sp=" + sp) + "&spr=https" + extra + "&sig=" + FakeSig;

    internal static string PaidToken => Token("sqlt-paid-test");
    internal static string CommunityToken => Token("sqlt-community-test");

    /// <summary>A bundle in the given edition state carrying <paramref name="token"/> (null = no upload block).</summary>
    internal static FakeBundleAccessor Bundle(FullTierState state, string? token)
    {
        var b = new FakeBundleAccessor();
        switch (state)
        {
            case FullTierState.NoLicenceUnlocked: b.IsUnlocked = false; break;
            case FullTierState.FreeTier: b.Tier = Tier.Free; break;
            case FullTierState.DemoLicence:
                b.Tier = Tier.Full;
                b.Features = b.Features with { DemoExpiryUtc = DateTime.UtcNow.AddDays(7) };
                break;
            case FullTierState.Available: b.Tier = Tier.Full; break;
        }
        b.UploadConfig = token is null ? null : new BundleUploadConfig(token);
        if (FullTierGate.Evaluate(b) != state) throw new InvalidOperationException($"rig built {FullTierGate.Evaluate(b)}, wanted {state}");
        return b;
    }

    /// <summary>
    /// The <c>consent</c> default of <see cref="MarkerService"/>: consented to the container this bundle's edition uses
    /// (SqldbaDefaultUpload.ContainerFor(FullTierGate.Evaluate(bundle))), so a caller that is not testing the consent
    /// (INV-U6-11) tests what it tested before stage D. A sentinel, never a container name.
    /// </summary>
    internal const string DefaultConsent = "(consented to this bundle's edition)";

    /// <summary>
    /// An AzureBlobExportService in marker mode over <paramref name="bundle"/>. <paramref name="consent"/>: the
    /// <c>SqldbaConsentContainer</c> on record; <see cref="DefaultConsent"/> (the default) means the bundle's edition's
    /// container, null means no key at all (fail-closed, SqldbaConsentTests), any other value is written as given.
    /// </summary>
    internal static AzureBlobExportService MarkerService(IBundleAccessor? bundle, ILogger<AzureBlobExportService>? logger = null,
        SQLTriage.Data.ToastBroadcast? toast = null, string uploadMethod = "sdk", bool compress = false, bool autoUpload = true,
        string? consent = DefaultConsent)
    {
        var values = new Dictionary<string, string?>
        {
            ["AzureBlobExport:AuthMode"] = SqldbaDefaultUpload.AuthModeMarker,
            ["AzureBlobExport:AutoUploadCsvs"] = autoUpload ? "true" : "false",
            ["AzureBlobExport:CompressUploads"] = compress ? "true" : "false",
            ["AzureBlobExport:UploadMethod"] = uploadMethod,
        };
        if (string.Equals(consent, DefaultConsent, StringComparison.Ordinal))
            consent = SqldbaDefaultUpload.ContainerFor(FullTierGate.Evaluate(bundle));
        if (consent != null) values["AzureBlobExport:SqldbaConsentContainer"] = consent;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new AzureBlobExportService(logger ?? new RecordingLogger<AzureBlobExportService>(), config, null, bundle, toast);
    }

    /// <summary>One request as the real SDK sent it.</summary>
    internal sealed record Sent(string Method, string Host, string Path, string Query, string? Comp, string? IfNoneMatch, string? BlobType, long Length);

    /// <summary>
    /// Records every request the SDK sends and answers it. PUT gets 201 unless <see cref="PutStatus"/> says otherwise;
    /// anything else gets 403 AuthorizationPermissionMismatch (what a create-only token earns for a read or a list).
    /// </summary>
    internal sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<Sent> Requests { get; } = new();
        public HttpStatusCode PutStatus { get; set; } = HttpStatusCode.Created;
        public string? PutErrorCode { get; set; }
        public string? PutErrorBody { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            long length = 0;
            if (request.Content != null) length = (await request.Content.ReadAsByteArrayAsync(ct)).LongLength;
            var q = request.RequestUri!.Query.TrimStart('?');
            var comp = q.Split('&').Select(p => p.Split('=', 2)).Where(kv => kv.Length == 2 && kv[0] == "comp").Select(kv => kv[1]).FirstOrDefault();
            string? H(string name) => request.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : null;
            Requests.Enqueue(new Sent(request.Method.Method, request.RequestUri.Host, Uri.UnescapeDataString(request.RequestUri.AbsolutePath),
                q, comp, H("If-None-Match"), H("x-ms-blob-type"), length));

            HttpResponseMessage r;
            if (request.Method == HttpMethod.Put && PutStatus == HttpStatusCode.Created)
            {
                r = new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                r.Headers.TryAddWithoutValidation("ETag", "\"0x8DCAFEFEEDBEEF0\"");
                r.Content.Headers.TryAddWithoutValidation("Last-Modified", DateTime.UtcNow.ToString("R"));
                r.Headers.TryAddWithoutValidation("x-ms-request-server-encrypted", "true");
            }
            else
            {
                var status = request.Method == HttpMethod.Put ? PutStatus : HttpStatusCode.Forbidden;
                var code = request.Method == HttpMethod.Put ? PutErrorCode ?? "InternalError" : "AuthorizationPermissionMismatch";
                var body = request.Method == HttpMethod.Put && PutErrorBody != null
                    ? PutErrorBody
                    : $"<?xml version=\"1.0\" encoding=\"utf-8\"?><Error><Code>{code}</Code><Message>refused</Message></Error>";
                r = new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/xml") };
                r.Headers.TryAddWithoutValidation("x-ms-error-code", code);
            }
            return r;
        }
    }

    // ── Page-state helpers: drive a Settings handler without a renderer (AzureBlobExportSecretTwinTests,
    //    SettingsSqldbaDefaultRenderTests) ──

    internal const BindingFlags AllMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static object? Get(object target, string name) =>
        target.GetType().GetField(name, AllMembers)?.GetValue(target) ?? target.GetType().GetProperty(name, AllMembers)?.GetValue(target);

    internal static void Set(object target, string name, object? value)
    {
        var t = target.GetType();
        if (t.GetField(name, AllMembers) is { } f) { f.SetValue(target, value); return; }
        (t.GetProperty(name, AllMembers) ?? throw new MissingMemberException(t.Name, name)).SetValue(target, value);
    }

    /// <summary>
    /// An unattached component's StateHasChanged throws ("render handle"). ComponentBase skips the render while one is
    /// already queued, so marking one queued lets a handler run to its end without a renderer.
    /// </summary>
    internal static void SuppressRender(object component)
    {
        var f = typeof(Microsoft.AspNetCore.Components.ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic);
        f.Should().NotBeNull("ComponentBase._hasPendingQueuedRender is how this test runs a handler without a renderer; "
            + "if the framework renamed it, find the new flag");
        f!.SetValue(component, true);
    }

    internal static HttpPipelineTransport Transport(RecordingHandler handler) => new HttpClientTransport(new HttpClient(handler));

    internal sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception), exception));
        public string All => string.Join("\n", Entries.Select(e => e.Message + " " + e.Exception));
    }
}
