/* In the name of God, the Merciful, the Compassionate */

// ── E18: anonymous /auth/me from the network is minimal (lane service-first-u8, C7.2) ──────────────
//
// An anonymous caller from the network learns only that it is not signed in. Whether RBAC is enforced,
// whether it arrived over loopback and whether it would hold the bootstrap hatch are reconnaissance.
// Loopback keeps the four fields. Asserted as SET EQUALITY over the JSON properties (critic B-19), so
// a field added later is caught as well as one put back. Real socket; the non-loopback address is
// this machine's own LAN IPv4 (ruling R16).

using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class AnonymousAuthMeTests
    {
        private static async Task<JsonElement> MeAsync(string baseAddress)
        {
            using var client = ApiSurfaceHost.Client(baseAddress);
            var text = await client.GetStringAsync("/auth/me");
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static string[] Names(JsonElement e) => e.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        [Fact]
        public async Task An_anonymous_lan_caller_is_told_only_that_it_is_not_signed_in()
        {
            await using var host = await ApiSurfaceHost.StartAsync();

            var me = await MeAsync(host.NonLoopbackBase);

            Assert.Equal(new[] { "authenticated" }, Names(me));
            Assert.False(me.GetProperty("authenticated").GetBoolean());
        }

        /// <summary>
        /// 127.0.0.1 reaches a dual-stack listener as ::ffff:127.0.0.1; [::1] is native IPv6 loopback.
        /// Both keep the four fields.
        /// </summary>
        [Fact]
        public async Task An_anonymous_loopback_caller_keeps_the_four_fields()
        {
            await using var host = await ApiSurfaceHost.StartAsync();

            foreach (var baseAddress in new[] { host.LoopbackBase, $"http://[::1]:{host.Port}" })
            {
                var me = await MeAsync(baseAddress);
                Assert.Equal(new[] { "authenticated", "bootstrapEligible", "enforced", "loopback" }, Names(me));
                Assert.False(me.GetProperty("authenticated").GetBoolean());
                Assert.True(me.GetProperty("loopback").GetBoolean(), baseAddress + " was not seen as loopback");
            }
        }

        // ── INV-8h (lane service-first-u8-stage4, SA-03): /auth/me reports the SAME trust admission decides ──

        [Fact]
        public async Task On_the_service_host_an_anonymous_loopback_caller_without_the_proof_is_not_bootstrap_eligible()
        {
            await using var host = await ApiSurfaceHost.StartAsync(hostInfo: SQLTriage.Data.Services.HostEnvironmentInfo.HeadlessService);

            var me = await MeAsync(host.LoopbackBase);
            Assert.True(me.GetProperty("loopback").GetBoolean());
            Assert.False(me.GetProperty("bootstrapEligible").GetBoolean(), "loopback alone reported the hatch on the service host");
        }

        [Fact]
        public async Task On_the_service_host_an_anonymous_loopback_caller_with_the_proof_is_bootstrap_eligible()
        {
            await using var host = await ApiSurfaceHost.StartAsync(hostInfo: SQLTriage.Data.Services.HostEnvironmentInfo.HeadlessService);

            using var client = ApiSurfaceHost.CookieClient(host.LoopbackBase);
            using (var minted = await client.GetAsync(ApiSurfaceHost.TestProofPath))
                Assert.True(minted.IsSuccessStatusCode);

            var me = JsonDocument.Parse(await client.GetStringAsync("/auth/me")).RootElement;
            Assert.False(me.GetProperty("authenticated").GetBoolean(), "the proof must never make the caller signed in");
            Assert.True(me.GetProperty("bootstrapEligible").GetBoolean());
        }
    }
}
