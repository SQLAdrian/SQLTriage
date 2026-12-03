/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using SQLTriage.Data.Services.Licensing;

namespace SQLTriage.Data.Services.Editions;

/// <summary>
/// The paid content kinds. Scoring, the compliance map and the roadmap are free by ruling and are
/// NOT kinds.
/// </summary>
// ConsolidationModel: the fourth entry of Config/paid-config-files.txt names this member.
public enum ContentKind { FixSteps, Costing, PeerBenchmark, ConsolidationModel }

/// <summary>The live view of which paid content kinds this install may show.</summary>
public interface IContentEntitlements
{
    /// <summary>True when the licence state allows <paramref name="kind"/> and, for a file-backed
    /// kind, the file is in the bundle.</summary>
    bool Has(ContentKind kind);

    /// <summary>The measured licence state (<see cref="FullTierGate.Evaluate"/>).</summary>
    FullTierState State { get; }

    /// <summary>Re-raised from <see cref="IBundleAccessor.BundleStateChanged"/>.</summary>
    event EventHandler? Changed;
}

/// <summary>
/// THE table (INV-U5a-1): whether a content kind is available is decided ONLY by
/// <see cref="Allows"/> over <see cref="FullTierGate.Evaluate"/>, plus file presence for file-backed
/// kinds. No other code tests Tier or IsDemo for content. Census: ContentEntitlementsTests.Allows_table;
/// the IL census FixTextCensusTests proves every fix-text display goes through FixStepsPresenter.
/// </summary>
public sealed class ContentEntitlements : IContentEntitlements
{
    private readonly IBundleAccessor _bundle;

    public ContentEntitlements(IBundleAccessor bundle)
    {
        _bundle = bundle ?? throw new ArgumentNullException(nameof(bundle));
        _bundle.BundleStateChanged += (s, e) => Changed?.Invoke(this, e);
    }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <inheritdoc/>
    public FullTierState State => FullTierGate.Evaluate(_bundle);

    /// <summary>
    /// Pure: the licence state decides. Demo = no fix steps and no capacity model file (ruled);
    /// demos DO get costing and peer benchmarks.
    /// </summary>
    public static bool Allows(FullTierState state, ContentKind kind) =>
        state == FullTierState.Available
        || (state == FullTierState.DemoLicence && kind is ContentKind.Costing or ContentKind.PeerBenchmark);

    /// <summary>Allows(...) AND, for file-backed kinds, the file is in the bundle. Never a defaults path.</summary>
    public bool Has(ContentKind kind) =>
        Allows(State, kind) && (EditionContent.FileFor(kind) is not { } path || _bundle.GetText(path) is not null);
}

/// <summary>
/// Paid config files that exist as DEV plaintext, and their kinds. The NAMES come from ONE list file,
/// Config/paid-config-files.txt (dev-only, never shipped; an embedded resource read at run time). Two
/// more readers: the corpus mint (`CorpusEncryptor --paid-config-list`) and PaidConfigsNeverShipTests
/// (the payload and public-tree denials). The fourth file (the capacity model file) is sourced from the corpus, never a
/// dev file, and is already Content-Removed in SQLTriage.csproj.
/// </summary>
public static class EditionContent
{
    /// <summary>The embedded resource's LogicalName in SQLTriage.csproj. Never rely on default naming.</summary>
    public const string ResourceName = "SQLTriage.PaidConfigFiles";

    private static readonly Lazy<IReadOnlyDictionary<string, ContentKind>> _paidConfigPaths = new(() =>
    {
        using var s = typeof(EditionContent).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The paid config list resource is missing.");
        return PaidConfigList.Parse(s);
    });

    /// <summary>
    /// The paid config paths ("Config/&lt;name&gt;") and their kinds, parsed once from the embedded list.
    /// A missing, empty or unparseable resource THROWS at first use; it never yields an empty
    /// dictionary. Liveness: PaidConfigListParseTests.Embedded_list_has_four_entries.
    /// </summary>
    public static IReadOnlyDictionary<string, ContentKind> PaidConfigPaths => _paidConfigPaths.Value;

    /// <summary>The kind of a paid config path, or null for every other path.</summary>
    public static ContentKind? KindForPath(string relativePath) =>
        relativePath is not null && PaidConfigPaths.TryGetValue(relativePath.Replace('\\', '/'), out var k) ? k : null;

    /// <summary>The bundle file a file-backed kind needs, or null for a kind decided by tier alone.</summary>
    public static string? FileFor(ContentKind kind) => kind switch
    {
        ContentKind.Costing => "Config/sql-licensing-pricing.json",
        ContentKind.PeerBenchmark => "Config/health-benchmark.json",
        ContentKind.ConsolidationModel => PathListedFor(ContentKind.ConsolidationModel),
        _ => null,   // FixSteps per check is tier-only; the alert file is gated by GetText itself
    };

    /// <summary>The path the embedded list names for <paramref name="kind"/> (the capacity model file).
    /// Guard: ContentEntitlementsTests.Full_without_the_model_file_has_no_consolidation_model.</summary>
    private static string? PathListedFor(ContentKind kind)
    {
        foreach (var kv in PaidConfigPaths)
            if (kv.Value == kind) return kv.Key;
        return null;
    }
}
