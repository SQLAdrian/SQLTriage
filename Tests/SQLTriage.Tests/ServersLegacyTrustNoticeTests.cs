/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// U8 C10.3/C10.4 (INV-8g, SB-20): the one-time legacy certificate-trust notice. Markup by RENDERING the extracted
/// parameter-only component (house HtmlRenderer); the "Got it" effect by calling
/// <see cref="ServerCertificateTrust.AcknowledgeLegacyNotice"/> directly against a real <see cref="UserSettingsService"/>
/// on a temp file. The notice keys on acknowledged record Ids, not one bool, so a legacy record that appears after
/// "Got it" is listed on its own.
/// </summary>
public sealed class ServersLegacyTrustNoticeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlt-legacy-trust-" + Guid.NewGuid().ToString("N"));

    public ServersLegacyTrustNoticeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static ServerConnection Legacy(string name) => new() { ServerNames = name, TrustServerCertificate = true };

    private static ServerConnection Granted(string name)
    {
        var c = new ServerConnection { ServerNames = name };
        ServerCertificateTrust.Grant(c, ServerCertificateTrust.ReasonTicked, DateTime.UtcNow);
        return c;
    }

    private static Task<string> Render(IReadOnlyList<ServerConnection> legacy, bool canAck = true) =>
        ServersTrustButtonRenderTests.RenderAsync<LegacyTrustNotice>(new Dictionary<string, object?>
        {
            [nameof(LegacyTrustNotice.Legacy)] = legacy,
            [nameof(LegacyTrustNotice.CanAck)] = canAck,
            [nameof(LegacyTrustNotice.OnAck)] = EventCallback.Empty,
        });

    [Fact]
    public async Task Two_legacy_records_make_one_notice_naming_both_and_a_granted_record_is_not_listed()
    {
        var all = new List<ServerConnection> { Legacy("old-a"), Granted("granted-b"), Legacy("old-c"), new() { ServerNames = "plain-d" } };
        var listed = ServerCertificateTrust.LegacyNoticeList(all, Array.Empty<string>());

        listed.Select(c => c.ServerNames).Should().Equal("old-a", "old-c");
        var html = await Render(listed);
        html.Should().Contain("These servers were added before certificate checking and still skip it");
        html.Should().Contain("old-a, old-c");
        html.Should().NotContain("granted-b");
        html.Should().NotContain("plain-d");
        html.Should().Contain("Got it");
        System.Text.RegularExpressions.Regex.Matches(html, "data-legacy-trust-notice").Count.Should().Be(1);
    }

    [Fact]
    public async Task After_got_it_there_is_no_notice_and_a_later_legacy_record_is_listed_alone()
    {
        var settings = new UserSettingsService(Path.Combine(_dir, "user-settings.json"));
        var all = new List<ServerConnection> { Legacy("old-a"), Legacy("old-c") };
        var listed = ServerCertificateTrust.LegacyNoticeList(all, settings.GetLegacyCertificateTrustNoticeAckedIds());

        ServerCertificateTrust.AcknowledgeLegacyNotice(settings, listed, canManageServers: true).Should().BeTrue();

        var after = ServerCertificateTrust.LegacyNoticeList(all, settings.GetLegacyCertificateTrustNoticeAckedIds());
        after.Should().BeEmpty();
        (await Render(after)).Should().NotContain("data-legacy-trust-notice");

        // A restored or copied connections file brings a legacy record in after the acknowledgement.
        all.Add(Legacy("restored-e"));
        var later = ServerCertificateTrust.LegacyNoticeList(all, settings.GetLegacyCertificateTrustNoticeAckedIds());
        later.Select(c => c.ServerNames).Should().Equal("restored-e");
        var html = await Render(later);
        html.Should().Contain("restored-e");
        html.Should().NotContain("old-a");

        // The acknowledgement survives a reload of the settings file.
        var reloaded = new UserSettingsService(Path.Combine(_dir, "user-settings.json"));
        reloaded.GetLegacyCertificateTrustNoticeAckedIds().Should().BeEquivalentTo(all.Take(2).Select(c => c.Id));
    }

    [Fact]
    public async Task Without_manage_servers_the_ack_is_refused_and_the_button_is_not_shown()
    {
        var settings = new UserSettingsService(Path.Combine(_dir, "user-settings.json"));
        var listed = new List<ServerConnection> { Legacy("old-a") };

        ServerCertificateTrust.AcknowledgeLegacyNotice(settings, listed, canManageServers: false).Should().BeFalse();
        settings.GetLegacyCertificateTrustNoticeAckedIds().Should().BeEmpty();

        var html = await Render(listed, canAck: false);
        html.Should().Contain("old-a");
        html.Should().NotContain("Got it");
    }

    [Fact]
    public void A_record_whose_trust_was_revoked_or_re_granted_leaves_the_list()
    {
        var a = Legacy("old-a");
        var b = Legacy("old-b");
        ServerCertificateTrust.Revoke(a);
        ServerCertificateTrust.Grant(b, ServerCertificateTrust.ReasonTicked, DateTime.UtcNow);
        ServerCertificateTrust.LegacyNoticeList(new[] { a, b }, null).Should().BeEmpty();
    }
}
