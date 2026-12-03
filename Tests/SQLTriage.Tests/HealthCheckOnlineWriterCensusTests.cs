/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// STRUCTURAL census for the defect class refused-query-marks-server-offline (meta
    /// defect-classes/refused-query-marks-server-offline.md), lane healthcheck-single-batch-and-honest-online, 2026-10-23.
    /// It reads the compiled IL of the product assembly (LoopbackTrustIl.CallsTo: every call/callvirt/newobj, decoded
    /// by SessionSafetyAnalyzer), finds every call of <c>ServerHealthStatus.set_IsOnline</c>, attributes each to the
    /// method a developer wrote (state machines and lambdas map back through SessionSafetyAnalyzer.Root/OriginName),
    /// and requires the writer set to be exactly HealthCheckService.ApplyPollOutcome, the one I1 decision. The setter
    /// is internal, so the compiler already limits writers to the product and test assemblies; this census is the
    /// guard inside the product. A positive specimen in THIS assembly proves the walk can see a writer.
    /// </summary>
    // Lane healthcheck-single-batch-and-honest-online (2026-10-23): an IL read of set_IsOnline call sites that asserts a set.
    [PinsNoProductNumber("pins no number about the product: asserts that the set of methods writing ServerHealthStatus.IsOnline is exactly "
        + "{HealthCheckService::ApplyPollOutcome} (a set), that the product walk found a writer at all (non-empty, liveness) "
        + "and that the walk finds the test assembly's specimen writer (presence); the site count it prints is information.")]
    public sealed class HealthCheckOnlineWriterCensusTests
    {
        private readonly ITestOutputHelper _out;
        public HealthCheckOnlineWriterCensusTests(ITestOutputHelper output) => _out = output;

        private static bool IsOnlineSetter(System.Reflection.MethodBase m)
            => m.DeclaringType == typeof(ServerHealthStatus) && m.Name == "set_" + nameof(ServerHealthStatus.IsOnline);

        [Fact]
        public void Only_ApplyPollOutcome_writes_IsOnline_in_the_product()
        {
            var sites = LoopbackTrustIl.CallsTo(IsOnlineSetter);
            Assert.NotEmpty(sites);   // not vacuous: the decision method itself writes it

            var owners = sites.Select(s => s.Key).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
            _out.WriteLine($"set_IsOnline call sites in the product IL: {sites.Count}; owning methods: {string.Join(", ", owners)}");

            var expected = nameof(HealthCheckService) + "::" + nameof(HealthCheckService.ApplyPollOutcome);
            Assert.True(owners.Count == 1 && owners[0] == expected,
                "INV I1 (refused-query-marks-server-offline): ServerHealthStatus.IsOnline may be written only by "
                + expected + ", the one honest-online decision. Found writers: " + string.Join("; ", owners));
        }

        [Fact]
        public void The_census_walk_finds_a_writer_when_one_exists()
        {
            var sites = LoopbackTrustIl.CallsTo(typeof(HealthCheckOnlineWriterCensusTests).Assembly, IsOnlineSetter);
            Assert.Contains(sites, s => s.Key == nameof(HealthCheckOnlineWriterSpecimen) + "::" + nameof(HealthCheckOnlineWriterSpecimen.MarkOffline));
        }
    }

    /// <summary>Positive specimen for HealthCheckOnlineWriterCensusTests: a second writer, compiled, never called.</summary>
    internal static class HealthCheckOnlineWriterSpecimen
    {
        internal static void MarkOffline(ServerHealthStatus status) => status.IsOnline = false;
    }
}
