/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE R2-3, the stored-text rule at the NavMenu health strip (lane bundle-lan-error-text, fix round 2) ────────
//
// The health strip's title= showed ConnectionHealthService's stored error (a server's exception text) on EVERY page,
// to every caller (PROVED by the gate from the LAN address). It now renders through SafeErrorText.ForStored with the
// phrase "server {name}": the desktop window reads the stored text; a LAN caller reads the house sentence naming the
// server, which ConnectionHealthService's own log line also names. Rendered by the static HtmlRenderer over the real
// container (LanErrorTextRig), with one offline reading planted in the singleton first.

using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class StoredFailureTitleRenderTests : IDisposable
    {
        private const string Canary = "SECRET-CANARY-health-title";
        private const string Server = "srv-lan-title";
        private readonly ITestOutputHelper _out;
        private readonly LanErrorTextRig _rig = new();

        public StoredFailureTitleRenderTests(ITestOutputHelper output) => _out = output;
        public void Dispose() => _rig.Dispose();

        internal static void PlantOffline(IServiceProvider sp, string server, string error)
        {
            var health = sp.GetRequiredService<ConnectionHealthService>();
            var f = typeof(ConnectionHealthService).GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic);
            f.Should().NotBeNull("ConnectionHealthService keeps its readings in _status");
            var map = (ConcurrentDictionary<string, ConnectionHealthService.HealthEntry>)f!.GetValue(health)!;
            map[server] = new ConnectionHealthService.HealthEntry(ConnectionHealthService.ServerStatus.Offline, DateTime.UtcNow, error);
        }

        private Task<string> Render(HostEnvironmentInfo host)
            => _rig.RenderHtmlAsync<SQLTriage.Components.Layout.NavMenu>(host, sp => PlantOffline(sp, Server, Canary));

        [Fact]
        public async Task The_desktop_window_reads_the_stored_health_error_in_the_title()
        {
            var html = await Render(HostEnvironmentInfo.Desktop);
            html.Should().Contain(Server, "the health strip rendered the planted server");
            html.Should().Contain(Canary);
        }

        [Fact]
        public async Task A_lan_caller_reads_the_server_reference_and_never_the_stored_error()
        {
            var html = await Render(HostEnvironmentInfo.HeadlessService);
            _out.WriteLine(html.Length > 3000 ? html[^3000..] : html);
            html.Should().Contain(Server, "the health strip rendered the planted server, so the absence below means something");
            html.Should().NotContain(Canary);
            html.Should().Contain("That did not work. The SQLTriage log has the details under server " + Server + ".");
        }
    }
}
