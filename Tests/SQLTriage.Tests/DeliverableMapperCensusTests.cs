/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I-1 (lane report-bundles-preserve-measured-message-and-offenders, 2026-10-23), STRUCTURAL: IL over the built product
/// assembly (ProductIl), both profiles. UNIVERSE: every owning member (lambdas, display classes and async state
/// machines mapped back to their owner; Razor pages are their generated classes) whose body calls a constructor
/// DECLARED ON <see cref="FindingRow"/>, <see cref="BundleFinding"/> or <see cref="RiskRegisterRow"/> (an object
/// initialiser and a target-typed new() are both a newobj of that constructor), plus every member of
/// <see cref="ReportBundleService"/> that constructs an AssessmentResult. RULE: each is the ONE mapper for that target
/// (FindingRowMapper.From, ReportBundleService.ToBundleFinding, .BuildRiskRow, .CorpusToAssessment), or an exemption
/// whose source is not a CheckResult, named with its reason and the compile fence it lives behind. Born from five
/// hand-built CheckResult -> FindingRow copies, none of which carried the offending objects and only one of which
/// carried BusinessImpact. ⚠ IL is configuration-specific: this pins ZERO offenders and a liveness floor, never a count.
/// A stale exemption fails only when its fence is compiled into this profile.
/// </summary>
public sealed class DeliverableMapperCensusTests
{
    private readonly ITestOutputHelper _out;

    public DeliverableMapperCensusTests(ITestOutputHelper output) => _out = output;

    private const string Svc = "SQLTriage.Data.Services.";

    /// <summary>The one constructing member per target type.</summary>
    private static readonly IReadOnlyDictionary<Type, string> Mapper = new Dictionary<Type, string>
    {
        [typeof(FindingRow)] = Svc + "FindingRowMapper.From",
        [typeof(BundleFinding)] = Svc + "ReportBundleService.ToBundleFinding",
        [typeof(RiskRegisterRow)] = Svc + "ReportBundleService.BuildRiskRow",
        [typeof(AssessmentResult)] = Svc + "ReportBundleService.CorpusToAssessment",
    };

    /// <summary>FindingRow builders whose source is NOT a CheckResult: (reason, compiled into this profile).</summary>
    internal static readonly IReadOnlyDictionary<string, (string Reason, bool Compiled)> Exempt =
        new Dictionary<string, (string, bool)>
        {
            ["SQLTriage.Pages.VulnerabilityAssessment.ExportVaQuestPdf"] =
                ("maps Microsoft VA AssessmentResult rows, not CheckResult", BuildModules.Reports.FindingsPdf),
            ["SQLTriage.Pages.VulnerabilityAssessment.ExportVaExecutiveBriefing"] =
                ("maps Microsoft VA AssessmentResult rows, not CheckResult", BuildModules.Reports.ExecutiveBriefing),
            [Svc + "HaDrPostureReportService.BuildRestoreVerifySection"] =
                ("maps restore-verification items, not CheckResult; the service is unfenced", true),
            [Svc + "AssessmentPdf.PerfExecFindings"] =
                ("maps the performance report model, not CheckResult (SQLTriagePrivate)", BuildModules.PerfReport),
            [Svc + "AssessmentPdf.BuildCioExecutiveReport"] =
                ("builds the recommendation card from a CIO report row, not CheckResult", BuildModules.Reports.CioExecutive),
        };

    /// <summary>The CheckResult -> FindingRow sites that must call the mapper: (owner, compiled into this profile).</summary>
    private static readonly IReadOnlyDictionary<string, bool> MapperCallers = new Dictionary<string, bool>
    {
        ["SQLTriage.Pages.QuickCheck.ExportQuestPdf"] = BuildModules.Reports.FindingsPdf,
        ["SQLTriage.Pages.QuickCheck.ExportExecutiveBriefing"] = BuildModules.Reports.ExecutiveBriefing,
        [Svc + "ScheduledReportService.ToFindingRow"] = true,
        ["SQLTriage.Cli.CliAuditHost.WriteFindingsPdf"] = BuildModules.Reports.FindingsPdf,
        [Svc + "HaDrPostureReportService.ToFindingRow"] = true,
    };

    /// <summary>Every test here rests on the product IL, which is configuration-specific: refuse a foreign build first
    /// (ProductCountGuardCensusTests). The floors are frozen on Release, both profiles (2026-10-23).</summary>
    private void Guard(string what) =>
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, what + " (report-bundles-msg 2026-10-23, Release)");

    private static bool Constructs(MethodBase callee, Type t) => callee is ConstructorInfo && callee.DeclaringType == t;

    /// <summary>Owner key -> the targets its body constructs.</summary>
    private static Dictionary<string, HashSet<Type>> Census()
    {
        var byOwner = new Dictionary<string, HashSet<Type>>(StringComparer.Ordinal);
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
                foreach (var c in ProductIl.Callees(m))
                    foreach (var target in Mapper.Keys)
                    {
                        if (!Constructs(c, target)) continue;
                        var owner = ProductIl.OwnerOf(m);
                        // AssessmentResult is in scope inside ReportBundleService only (the VA scan builds its own).
                        if (target == typeof(AssessmentResult) && owner.Type != typeof(ReportBundleService)) continue;
                        if (!byOwner.TryGetValue(owner.Key, out var set)) byOwner[owner.Key] = set = new HashSet<Type>();
                        set.Add(target);
                    }
        return byOwner;
    }

    [Fact]
    public void Every_deliverable_row_is_built_by_its_one_mapper_or_a_named_exemption()
    {
        Guard("the deliverable mapper census (zero offenders)");
        var census = Census();
        foreach (var kv in census.OrderBy(k => k.Key))
            _out.WriteLine($"{kv.Key}: {string.Join(", ", kv.Value.Select(t => t.Name))}");

        var offenders = census
            .SelectMany(kv => kv.Value.Select(t => (Owner: kv.Key, Target: t)))
            .Where(x => x.Owner != Mapper[x.Target]
                     && !(x.Target == typeof(FindingRow) && Exempt.ContainsKey(x.Owner)))
            .Select(x => $"{x.Owner} builds {x.Target.Name} by hand")
            .ToList();

        Assert.True(offenders.Count == 0,
            "a deliverable row is built outside its mapper (I-1; route it through the mapper, or exempt it with the reason "
            + "its source is not a CheckResult):\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Liveness_each_mapper_is_seen_and_no_exemption_is_stale()
    {
        Guard("the deliverable mapper census liveness floors");
        var census = Census();

        foreach (var (target, owner) in Mapper)
            Assert.True(census.TryGetValue(owner, out var set) && set.Contains(target),
                $"liveness: the census did not see {owner} construct {target.Name}; the IL walk or the owner mapping is broken");

        var stale = Exempt.Where(e => e.Value.Compiled && !census.ContainsKey(e.Key)).Select(e => e.Key).ToList();
        Assert.True(stale.Count == 0, "exemptions that no longer construct a FindingRow (remove them):\n" + string.Join("\n", stale));
    }

    [Fact]
    public void Every_CheckResult_to_FindingRow_site_calls_the_mapper()
    {
        Guard("the mapper-caller floor");
        var callers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (caller, callee) in ProductIl.AllCalls())
            if (ProductIl.Is(callee, typeof(FindingRowMapper), nameof(FindingRowMapper.From))) callers.Add(ProductIl.OwnerOf(caller).Key);
        foreach (var c in callers.OrderBy(x => x)) _out.WriteLine("calls the mapper: " + c);

        var missing = MapperCallers.Where(s => s.Value && !callers.Contains(s.Key)).Select(s => s.Key).ToList();
        Assert.True(missing.Count == 0, "a CheckResult -> FindingRow site no longer calls FindingRowMapper.From:\n" + string.Join("\n", missing));
    }
}
