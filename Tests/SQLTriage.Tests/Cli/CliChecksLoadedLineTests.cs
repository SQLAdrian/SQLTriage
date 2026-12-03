/* In the name of God, the Merciful, the Compassionate */

using System;
using SQLTriage.Cli;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Cli;

public class CliChecksLoadedLineTests
{
    private const string FreeBundlePath = @"C:\path\free-bundle.dat";

    [Fact]
    public void Free_tier_names_tier_free_and_bundle_path()
    {
        var line = CliAuditHost.ComposeChecksLoadedLine("audit", 537, Tier.Free, FreeBundlePath);

        Assert.Equal($"SQLTriage --audit: 537 checks loaded (tier=Free, bundle: {FreeBundlePath})", line);
        Assert.Contains("tier=Free", line, StringComparison.Ordinal);
        Assert.Contains(FreeBundlePath, line, StringComparison.Ordinal);
    }

    [Fact]
    public void Full_tier_names_tier_full_and_licensed_bundle_without_free_bundle_path()
    {
        var line = CliAuditHost.ComposeChecksLoadedLine("audit", 537, Tier.Full, FreeBundlePath);

        Assert.Equal("SQLTriage --audit: 537 checks loaded (tier=Full, licensed bundle)", line);
        Assert.Contains("tier=Full", line, StringComparison.Ordinal);
        Assert.Contains("licensed bundle", line, StringComparison.Ordinal);
        Assert.DoesNotContain(FreeBundlePath, line, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_tiers_include_checks_loaded_and_count()
    {
        var free = CliAuditHost.ComposeChecksLoadedLine("audit", 537, Tier.Free, FreeBundlePath);
        var full = CliAuditHost.ComposeChecksLoadedLine("audit", 537, Tier.Full, FreeBundlePath);

        Assert.Contains("537 checks loaded", free, StringComparison.Ordinal);
        Assert.Contains("537 checks loaded", full, StringComparison.Ordinal);
    }

    [Fact]
    public void Audit_and_import_modes_start_with_matching_prefix()
    {
        var auditLine = CliAuditHost.ComposeChecksLoadedLine("audit", 537, Tier.Full, FreeBundlePath);
        var importLine = CliAuditHost.ComposeChecksLoadedLine("import", 537, Tier.Full, FreeBundlePath);

        Assert.StartsWith("SQLTriage --audit: ", auditLine, StringComparison.Ordinal);
        Assert.StartsWith("SQLTriage --import: ", importLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Null_tier_prints_tier_unknown_and_omits_bundle_path()
    {
        var line = CliAuditHost.ComposeChecksLoadedLine("audit", 537, tier: null, FreeBundlePath);

        Assert.Equal("SQLTriage --audit: 537 checks loaded (tier=unknown)", line);
        Assert.Contains("tier=unknown", line, StringComparison.Ordinal);
        Assert.DoesNotContain(FreeBundlePath, line, StringComparison.Ordinal);
    }
}
