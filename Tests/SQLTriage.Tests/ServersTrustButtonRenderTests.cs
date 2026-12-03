/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// U8 C11.3 (INV-8g): the "Trust this server's certificate" offer. Markup is asserted by RENDERING the extracted
/// parameter-only component through the house HtmlRenderer (as Gated/PainNowPanelRenderTests; there is no bUnit);
/// the handler's effect is asserted by calling <see cref="ServerCertificateTrust.TrustAfterError"/> directly
/// (ServerCertificateTrustTests holds its whole decision table; this class pins the render half and one end-to-end
/// row from a real certificate exception to a saved grant).
/// </summary>
public class ServersTrustButtonRenderTests
{
    internal static async Task<string> RenderAsync<TComponent>(IDictionary<string, object?> parameters) where TComponent : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
        await using var provider = services.BuildServiceProvider();
        var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
        await using var renderer = new HtmlRenderer(provider, loggerFactory);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters));
            return output.ToHtmlString();
        });
        return WebUtility.HtmlDecode(html);
    }

    private static Task<string> Offer(IReadOnlyList<string> servers, bool canTrust) =>
        RenderAsync<CertificateTrustOffer>(new Dictionary<string, object?>
        {
            [nameof(CertificateTrustOffer.Servers)] = servers,
            [nameof(CertificateTrustOffer.CanTrust)] = canTrust,
            [nameof(CertificateTrustOffer.OnTrust)] = EventCallback.Empty,
        });

    [Fact]
    public async Task A_certificate_failure_offers_the_button_to_a_caller_who_may_change_servers()
    {
        var html = await Offer(new[] { @".\NEW2022" }, canTrust: true);
        html.Should().Contain("Trust this server's certificate");
        html.Should().Contain(@"Certificate not trusted for: .\NEW2022");
    }

    [Fact]
    public async Task A_viewer_never_sees_the_button()
    {
        var html = await Offer(new[] { @".\NEW2022" }, canTrust: false);
        html.Should().NotContain("Trust this server's certificate");
        html.Should().NotContain("data-cert-trust-offer");
    }

    [Fact]
    public async Task No_certificate_failure_no_button()
    {
        (await Offer(Array.Empty<string>(), canTrust: true)).Should().NotContain("data-cert-trust-offer");
    }

    [Fact]
    public async Task The_offer_list_comes_from_the_hint_and_the_handler_saves_an_after_error_grant()
    {
        // End to end over the real pieces the page wires: the PROVED certificate shape -> FixHints -> the offer list
        // the page computes -> the rendered button -> the extracted handler's saved grant.
        var certEx = SqlExceptionTestFactory.CreateWithInner(FixHints.UntrustedRootCode, 1,
            new System.ComponentModel.Win32Exception(FixHints.UntrustedRootCode));
        var failures = new[]
        {
            new ConnectionTestFailure("certsrv", certEx.Message, FixHints.For(certEx, FixContext.ConnectionTest)),
            new ConnectionTestFailure("downsrv", "timeout", FixHints.ForSqlError(-2, FixContext.ConnectionTest)),
        };
        var offer = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(
            System.Linq.Enumerable.Where(failures, f => FixHints.OffersCertificateTrust(f.Hint)), f => f.ServerName));
        offer.Should().Equal("certsrv");
        (await Offer(offer, canTrust: true)).Should().Contain("Trust this server's certificate");

        var rec = new SQLTriage.Data.Models.ServerConnection { ServerNames = "certsrv" };
        var mgr = new ServerCertificateTrustTests.FakeConnections(rec);
        ServerCertificateTrust.TrustAfterError(mgr, rec.Id, canManageServers: true, DateTime.UtcNow, null).Should().BeSameAs(rec);
        rec.TrustServerCertificate.Should().BeTrue();
        rec.TrustServerCertificateReason.Should().Be(ServerCertificateTrust.ReasonAfterError);
    }
}
