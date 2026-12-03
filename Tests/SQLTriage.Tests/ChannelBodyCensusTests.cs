/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE, the channel half, structurally (lane bundle-lan-error-text, M3, 2026-10-26) ───────────────────────────
//
// Every HttpContent.ReadAsStringAsync result in NotificationChannelService flows only to (a) a logger call, directly or
// through ChannelErrorText.Body whose result must itself go straight to a logger call (narrowed in fix round 2, R2-2: a
// body no longer reaches client-visible text even capped), or (b) a JSON parse (System.Text.Json.JsonDocument.Parse,
// the Graph token response). Never to a ChannelDispatchResult, a test result, a thrown message or any other call.
//
// STRUCTURE, over IL, per READ (not per method). For each read: the first TaskAwaiter<string>.GetResult after it is the
// await that yields the body. From there the ONE shared sink walk, ExceptionTextIl.FollowRead (since 2026-10-27, lane
// handled-exception-text-in-results-and-api: this census and DataExceptionTextCensusTests share it; no second copy),
// follows the body over the control-flow graph through locals, hoisted fields and string builders to every consumer,
// which must be (a)-(c). Changed by the shared walk, said plainly: a bool or int answer about the body (string.Length,
// Contains, a null test) is a classifier, allowed, where this census used to flag it; everything that can carry the
// text onward is still followed, and a store, a return or any other call is an offender. A read whose slot cannot be
// followed is an offender too (fails closed). Compiler-generated state machines are walked as the methods they are;
// their owner names the site.
//
// Residual, declared: a read whose body is used ONLY to decide a branch is reported (fails closed); a body copied by a
// call the walk allows (a logger) is not followed further. Pins no number: every assertion is a presence or an
// emptiness (its [PinsNoProductNumber] mark says so, read by ProductCountGuardCensusTests).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    [PinsNoProductNumber("pins no number: asserts an EMPTINESS (NotificationChannelService response-body reads whose result reaches anything but "
        + "a logger, JsonDocument.Parse or ChannelErrorText.Body) and PRESENCES (the named reads are seen; one flows to Body; "
        + "each specimen is read and judged); the uses it prints are information.")]
    public sealed class ChannelBodyCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ChannelBodyCensusTests(ITestOutputHelper output) => _out = output;

        internal sealed record Read(string Owner, string Method, int Offset, List<string> Uses, List<string> Offences);

        [Fact]
        public void Every_response_body_in_NotificationChannelService_reaches_only_a_logger_a_json_parse_or_ChannelErrorText()
        {
            var reads = Reads(typeof(NotificationChannelService));
            foreach (var r in reads) _out.WriteLine($"{r.Owner} [{r.Method} IL_{r.Offset:X4}] uses: {string.Join(", ", r.Uses)}");

            // Liveness: the walk sees the reads it exists for, folded to the methods a person wrote.
            foreach (var owner in new[] { "AcquireGraphTokenAsync", "SendEmailViaGraphAsync", "SendTeamsAsync", "SendSlackAsync",
                         "SendWebhookAsync", "SendPagerDutyAsync", "SendServiceNowAsync", "TestServiceNowAsync" })
                reads.Should().Contain(r => r.Owner.EndsWith("." + owner, StringComparison.Ordinal),
                    $"the census must see the body read in {owner}. WHAT TO CHECK: the state-machine owner folding");
            reads.Should().Contain(r => r.Uses.Any(u => u.StartsWith("ChannelErrorText.Body -> logger", StringComparison.Ordinal)),
                "at least one read flows through ChannelErrorText.Body to a logger, or the detector reads nothing");

            var offenders = reads.Where(r => r.Offences.Count > 0)
                .Select(r => $"{r.Owner} [{r.Method} IL_{r.Offset:X4}]: {string.Join("; ", r.Offences)}").ToList();
            offenders.Should().BeEmpty("a channel response body can echo a secret and is stored in task history and toasted, so it "
                + "may reach only a logger, a JSON parse or ChannelErrorText.Body: " + string.Join(" | ", offenders)
                + ". WHAT TO CHECK: wrap it as ChannelErrorText.Body(body, secrets).");
        }

        [Fact]
        public void Specimens_prove_the_detector_sees_a_raw_body_and_passes_a_safe_one()
        {
            var bad = Reads(typeof(BodySpecimens.Bad));
            bad.Should().NotBeEmpty();
            bad.Should().OnlyContain(r => r.Offences.Count > 0, "every Bad specimen hands the raw body onward");
            foreach (var name in new[] { "ReturnsRaw", "InterpolatesRaw", "CapsByHand", "WrappedIntoDetail" })
                bad.Should().Contain(r => r.Owner.EndsWith("." + name, StringComparison.Ordinal), $"specimen {name} must be read");

            var good = Reads(typeof(BodySpecimens.Good));
            good.Should().NotBeEmpty();
            good.Where(r => r.Offences.Count > 0).Select(r => r.Owner + ": " + string.Join("; ", r.Offences)).Should().BeEmpty();
        }

        // ── The walk ────────────────────────────────────────────────────────────────────────────────────────────

        private static IEnumerable<Type> WithNested(Type t)
        {
            yield return t;
            foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                foreach (var x in WithNested(n)) yield return x;
        }

        internal static List<Read> Reads(Type root)
        {
            var types = WithNested(root).ToList();
            var machines = ExceptionTextIl.Machines(types);
            var list = new List<Read>();
            foreach (var t in types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    for (var i = 0; i < code.Count; i++)
                    {
                        if (!IsCall(code[i].Op)) continue;
                        var called = I1ConfigStoreAnalyzer.Resolve(m.Module, code[i].Token, m);
                        if (called is not { Name: "ReadAsStringAsync" } || called.DeclaringType != typeof(HttpContent)) continue;
                        list.Add(Follow(m, il, code, i, ExceptionTextIl.OwnerKey(m, machines)));
                    }
                }
            return list;
        }

        private static bool IsCall(OpCode op) => op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj;

        private static Read Follow(MethodBase m, byte[] il, List<I1ConfigStoreAnalyzer.Instr> code, int read, string owner)
        {
            var uses = new List<string>();
            var offences = new List<string>();
            var r = new Read(owner, (m.DeclaringType?.Name ?? "?") + "::" + m.Name, code[read].Offset, uses, offences);

            // 1. the await that yields the body: the first TaskAwaiter<string>.GetResult after the read.
            int g = -1;
            for (var k = read + 1; k < code.Count && g < 0; k++)
            {
                if (!IsCall(code[k].Op)) continue;
                var c = I1ConfigStoreAnalyzer.Resolve(m.Module, code[k].Token, m);
                if (c is MethodInfo { Name: "GetResult" } gi && gi.ReturnType == typeof(string)) g = k;
            }
            if (g < 0 || g + 1 >= code.Count) { offences.Add("no awaited string result found"); return r; }

            // 2. the ONE shared sink walk (ExceptionTextIl.FollowRead, lane handled-exception-text-in-results-and-api):
            // the body's local or hoisted field, to every consumer.
            foreach (var sink in ExceptionTextIl.FollowRead(m, il, code, g))
            {
                uses.Add(sink.Use);
                if (!sink.Allowed) offences.Add(sink.Use);
            }
            if (uses.Count == 0) offences.Add("the body is read and never used (the walk saw no use of it)");
            return r;
        }
    }

    /// <summary>Specimens for ChannelBodyCensusTests. Never called; only their IL is read.</summary>
    internal static class BodySpecimens
    {
        internal sealed class Bad
        {
            internal static async Task<string> ReturnsRaw(HttpResponseMessage response)
            {
                var body = await response.Content.ReadAsStringAsync();
                return body;
            }

            internal static async Task<string> InterpolatesRaw(HttpResponseMessage response)
            {
                var body = await response.Content.ReadAsStringAsync();
                return $"HTTP {(int)response.StatusCode}: {body}";
            }

            internal static async Task<string> CapsByHand(HttpResponseMessage response)
            {
                var body = await response.Content.ReadAsStringAsync();
                return $"HTTP {(int)response.StatusCode}: {(body.Length > 200 ? body[..200] : body)}";
            }

            /// <summary>R2-2: a capped, redacted body in client-visible text is still a body in client-visible text.</summary>
            internal static async Task<string> WrappedIntoDetail(HttpResponseMessage response, string secret)
            {
                var secrets = new[] { secret };
                var body = await response.Content.ReadAsStringAsync();
                return $"HTTP {(int)response.StatusCode}: {ChannelErrorText.Body(body, secrets)}";
            }
        }

        internal sealed class Good
        {
            internal static async Task<string> WrappedIntoLog(HttpResponseMessage response, string secret, Microsoft.Extensions.Logging.ILogger log)
            {
                var secrets = new[] { secret };
                var body = await response.Content.ReadAsStringAsync();
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, "returned {Code}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                return $"HTTP {(int)response.StatusCode}";
            }

            internal static async Task<string> Parsed(HttpResponseMessage response, string secret)
            {
                var secrets = new[] { secret };
                var body = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("access_token", out var t))
                    throw new InvalidOperationException("No access_token in the token response.");
                return t.GetString()!;
            }
        }
    }
}
