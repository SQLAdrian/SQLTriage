/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane patch-currency (2026-11-10): the wiring rows of the brief's shape table that live outside
/// BuildCatalogueService. B8 (the probe reads the build in a statement that needs no permission), B9 (Test connection and
/// Refresh All drop BOTH caches of a server's build: the page's and LicensingEstimator's) and B10 (one patch line per
/// successful server). The B9 rows read IL (structure); the B8 and B10 rows read characters and are TRIPWIRES, said at each.
/// </summary>
[PinsNoProductNumber("pins no number: asserts call edges (B9), a cache membership (B9), and that every literal reading "
    + "SERVERPROPERTY('ProductVersion') carries EngineEdition and no DMV (B8: a set, a presence, an absence)")]
public sealed class PatchLevelWiringTests
{
    private static string Owner(MethodBase m) => ProductIl.OwnerOf(m).Key;

    private static bool Calls(string ownerKey, Type declaring, string name) =>
        ProductIl.AllCalls().Any(c => Owner(c.Caller) == ownerKey && c.Callee.DeclaringType == declaring && c.Callee.Name == name);

    // B9 (C16), STRUCTURAL: the page's two refresh paths call ForgetServerBuild, which drops both caches.
    [Theory]
    [InlineData("TestConnection")]
    [InlineData("RefreshAllConnections")]
    public void B9_refresh_paths_forget_the_servers_build(string handler)
    {
        var page = ProductIl.Product.GetType("SQLTriage.Pages.Servers", throwOnError: true)!;
        Assert.True(Calls("SQLTriage.Pages.Servers." + handler, page, "ForgetServerBuild"),
            $"Servers.{handler} no longer calls ForgetServerBuild: a server patched while SQLTriage runs keeps its old build");
        Assert.True(Calls("SQLTriage.Pages.Servers.ForgetServerBuild", typeof(LicensingEstimator), nameof(LicensingEstimator.Forget)),
            "Servers.ForgetServerBuild no longer drops LicensingEstimator's cached probe");
    }

    // B9: Forget drops exactly the named server's cached probe.
    [Fact]
    public void B9_forget_drops_the_cached_probe_for_that_server_only()
    {
        var est = new LicensingEstimator(NullLogger<LicensingEstimator>.Instance, connections: null!, new FakeBundleAccessor());
        var cache = (ConcurrentDictionary<string, ServerLicensingFacts>)typeof(LicensingEstimator)
            .GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(est)!;
        cache["SRV-A"] = new ServerLicensingFacts { ServerName = "SRV-A", ProductVersion = "16.0.4275.2" };
        cache["SRV-B"] = new ServerLicensingFacts { ServerName = "SRV-B", ProductVersion = "14.0.2140.2" };

        est.Forget("srv-a");   // the cache is case-insensitive, as the server names are

        Assert.False(cache.ContainsKey("SRV-A"));
        Assert.True(cache.ContainsKey("SRV-B"));
    }

    /// <summary>
    /// B8, ⚠ a TRIPWIRE on characters (the literals of LicensingEstimator.ProbeServerAsync), not the guarantee: the statement
    /// that reads ProductVersion reads SERVERPROPERTY only (no permission needed) and carries EngineEdition; the
    /// sys.dm_os_sys_info read is a separate statement. The session-safety half is structural:
    /// SessionSafetyCensusTests (both statements carry the preamble, so ProbeServerAsync is off its debt list).
    /// </summary>
    [Fact]
    public void B8_the_build_is_read_in_a_statement_that_touches_no_dmv_Tripwire()
    {
        var literals = ProductIl.Methods(typeof(LicensingEstimator))
            .SelectMany(ProductIl.WithStateMachine)
            .SelectMany(Literals)
            .ToList();
        // Every statement that reads the build (a set, not a count: the census ProductCountGuardCensusTests treats
        // Assert.Single as a pinned number) carries EngineEdition and touches no DMV.
        var buildReads = literals.Where(l => l.Contains("SERVERPROPERTY('ProductVersion')", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(buildReads);
        Assert.All(buildReads, buildRead =>
        {
            Assert.Contains("SERVERPROPERTY('EngineEdition')", buildRead);
            Assert.DoesNotContain("dm_os_sys_info", buildRead);
        });
        Assert.Contains(literals, l => l.Contains("sys.dm_os_sys_info", StringComparison.Ordinal));
    }

    private static System.Collections.Generic.IEnumerable<string> Literals(MethodBase m)
    {
        byte[]? il = null;
        try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is not { Length: > 0 }) yield break;
        foreach (var ins in SessionSafetyAnalyzer.Decode(il))
        {
            if (ins.Op != OpCodes.Ldstr) continue;
            string? s = null;
            try { s = m.Module.ResolveString(ins.Token); } catch { }
            if (s is not null) yield return s;
        }
    }

    /// <summary>
    /// B10, ⚠ a TRIPWIRE on the shipped markup's characters (Markup/Servers.razor, copied by the test project), not the
    /// guarantee: the patch column iterates every successful server instead of taking the first. The IL census
    /// (BuildStatusReadCensusTests) is what holds the words to Describe.
    /// </summary>
    [Fact]
    public void B10_the_patch_column_has_one_line_per_successful_server_Tripwire()
    {
        var markup = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Markup", "Servers.razor"));
        var start = markup.IndexOf("<div class=\"sr-patching\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "the Servers card has no sr-patching column");
        var end = markup.IndexOf("<div class=\"server-actions\"", start, StringComparison.Ordinal);
        Assert.True(end > start, "the sr-patching column is not followed by server-actions");
        var column = markup[start..end];
        Assert.Matches(new Regex(@"foreach \(var \w+ in conn\.SuccessfulServers\)"), column);
        Assert.DoesNotContain("SuccessfulServers.First()", column);
        Assert.Contains("DescribeServer", markup);
    }
}
