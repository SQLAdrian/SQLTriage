/* In the name of God, the Merciful, the Compassionate */

// ── INV-8f widened: the one predicate for a page with password fields (lane service-first-u8-stage4b, B5) ──
//
// SecretEntryPolicy.Decide, as ruled by Adrian on 2026-10-14 (the refusal follows RequireHttpsFromOtherMachines):
// not marked, or not browser hosted, or HTTPS, or loopback -> Render; else the setting on -> Refuse; else
// RenderWithWarning. All 32 rows against an oracle written from the ruling. Built on LocalPasswordTransport.Allowed.

using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Components;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class SecretEntryPolicyTests
    {
        public static IEnumerable<object[]> AllRows()
        {
            foreach (var marked in new[] { false, true })
            foreach (var browser in new[] { false, true })
            foreach (var loopback in new[] { false, true })
            foreach (var https in new[] { false, true })
            foreach (var require in new[] { false, true })
                yield return new object[] { marked, browser, loopback, https, require };
        }

        private static SecretEntryDecision Oracle(bool marked, bool browser, bool loopback, bool https, bool require)
        {
            if (!marked || !browser || https || loopback) return SecretEntryDecision.Render;
            return require ? SecretEntryDecision.Refuse : SecretEntryDecision.RenderWithWarning;
        }

        [Theory]
        [MemberData(nameof(AllRows))]
        public void Decide_matches_the_table(bool marked, bool isBrowserHosted, bool loopback, bool isHttps, bool requireHttps)
        {
            var expected = Oracle(marked, isBrowserHosted, loopback, isHttps, requireHttps);
            Assert.Equal(expected, SecretEntryPolicy.Decide(marked, isBrowserHosted, loopback, isHttps, requireHttps));

            var pageType = marked ? typeof(MarkedTestPage) : typeof(UnmarkedTestPage);
            Assert.Equal(expected, SecretEntryPolicy.Decide(pageType, isBrowserHosted, loopback, isHttps, requireHttps));
        }

        [Fact]
        public void A_null_page_type_always_renders()
        {
            Assert.False(SecretEntryPolicy.IsMarked(null));
            Assert.Equal(SecretEntryDecision.Render,
                SecretEntryPolicy.Decide((Type?)null, isBrowserHosted: true, loopback: false, isHttps: false, requireHttps: true));
        }

        [Fact]
        public void The_mark_is_read_from_the_page_type_only()
        {
            Assert.True(SecretEntryPolicy.IsMarked(typeof(MarkedTestPage)));
            Assert.False(SecretEntryPolicy.IsMarked(typeof(UnmarkedTestPage)));
            // Inherited = false: a subclass of a marked page is judged on its own mark.
            Assert.False(SecretEntryPolicy.IsMarked(typeof(SubclassOfMarkedTestPage)));
        }

        [CarriesSecretInput]
        internal class MarkedTestPage : ComponentBase { }

        internal sealed class SubclassOfMarkedTestPage : MarkedTestPage { }

        internal sealed class UnmarkedTestPage : ComponentBase { }
    }
}
