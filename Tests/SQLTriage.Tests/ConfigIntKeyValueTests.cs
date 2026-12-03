/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using Xunit;
// SQLTriage.Data has its own LogLevel; this file means the Microsoft.Extensions.Logging one.
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane ll-config-int-keys (queue item config-validator-integer-keys-read-non-numbers-as-absent), after GAP-5's
/// <see cref="CheckTimeoutValueTests"/>. INVARIANT: an integer setting whose value is not a number reads as ABSENT (its
/// reader's own default) at EVERY reader, <see cref="ConfigurationValidator"/> warns once naming the key and the default,
/// and the app starts. A page that shows the setting shows the value the readers use. The one tolerant reader is
/// <see cref="ConfigInt"/>.
/// </summary>
public class ConfigIntKeyValueTests
{
    /// <summary>The six integer keys the validator range-checks, each with a number out of its range.</summary>
    public static IEnumerable<object[]> ValidatorKeys() => new[]
    {
        new object[] { "MaxQueryRows", "0" },
        new object[] { "RefreshIntervalSeconds", "5000" },
        new object[] { "MaxCacheSizeMB", "5" },
        new object[] { "CacheEvictionHours", "1000" },
        new object[] { "ConnectionPool:MaxSize", "2" },
        new object[] { "AuditLogRetentionDays", "400" },
    };

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    private static string Repo(params string[] parts) =>
        Path.Combine(new[] { RawPassedScan.RepoRoot().FullName }.Concat(parts).ToArray());

    // ── the shared reader ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("5m")]
    [InlineData("abc")]
    [InlineData("12.5")]
    [InlineData("99999999999")]
    public void A_value_that_is_not_a_number_reads_as_the_callers_default(string value)
    {
        ConfigInt.Read(Config(("K", value)), "K", 42, out var unreadable).Should().Be(42);
        unreadable.Should().BeTrue();
        ConfigInt.Read(Config(("K", value)), "K", 7).Should().Be(7);
    }

    [Fact]
    public void A_number_reads_as_written_and_an_absent_key_as_the_default_with_no_warning_flag()
    {
        ConfigInt.Read(Config(("K", "45")), "K", 7, out var numberUnreadable).Should().Be(45);
        numberUnreadable.Should().BeFalse();
        ConfigInt.Read(Config(), "K", 7, out var absentUnreadable).Should().Be(7);
        absentUnreadable.Should().BeFalse();
        ConfigInt.Read(null, "K", 7, out var nullUnreadable).Should().Be(7);
        nullUnreadable.Should().BeFalse();
    }

    // ── the validator ────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("MaxQueryRows")]
    [InlineData("RefreshIntervalSeconds")]
    [InlineData("MaxCacheSizeMB")]
    [InlineData("CacheEvictionHours")]
    [InlineData("ConnectionPool:MaxSize")]
    [InlineData("AuditLogRetentionDays")]
    public void A_value_that_is_not_a_number_does_not_fail_validation_and_warns_once_naming_the_key(string key)
    {
        var log = new WarningLog();
        var (isValid, errors) = new ConfigurationValidator(Config((key, "5m")), log).Validate();

        isValid.Should().BeTrue();
        errors.Should().NotContain(e => e.Contains(key));
        log.Warnings.Count(w => w.Contains(key + " is not a number", StringComparison.Ordinal)).Should().Be(1);
    }

    [Theory]
    [InlineData("MaxQueryRows", QueryExecutor.DefaultMaxQueryRows)]
    [InlineData("RefreshIntervalSeconds", UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds)]
    [InlineData("MaxCacheSizeMB", CacheEvictionService.DefaultMaxCacheSizeMB)]
    [InlineData("CacheEvictionHours", CacheEvictionService.DefaultEvictionHours)]
    [InlineData("ConnectionPool:MaxSize", SqlConnectionPoolService.DefaultMaxPerServer)]
    public void The_warning_names_the_default_the_readers_use(string key, int usedDefault)
    {
        var log = new WarningLog();
        new ConfigurationValidator(Config((key, "5m")), log).Validate();
        log.Warnings.Should().Contain(w => w.Contains(key, StringComparison.Ordinal) && w.EndsWith("so SQLTriage uses " + usedDefault, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(ValidatorKeys))]
    public void A_number_out_of_range_is_still_a_validation_error(string key, string outOfRange)
    {
        var (isValid, errors) = new ConfigurationValidator(Config((key, outOfRange)), NullLogger<ConfigurationValidator>.Instance).Validate();
        isValid.Should().BeFalse();
        errors.Should().Contain(e => e.Contains(key));
    }

    // ── the other readers (the real constructors, as DI builds them) ─────────────────────────────

    [Fact]
    public void QueryExecutor_starts_when_MaxQueryRows_is_not_a_number()
    {
        var act = () => new QueryExecutor(
            new SqlServerConnectionFactory("Server=(local);Database=master;Integrated Security=true;"),
            new DashboardConfigService(NullLogger<DashboardConfigService>.Instance),
            Config(("MaxQueryRows", "5m")),
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
            new ResilienceService());
        act.Should().NotThrow();
    }

    [Fact]
    public void CachingQueryExecutor_starts_when_CacheEvictionHours_is_not_a_number()
    {
        using var store = new liveQueriesCacheStore();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var configService = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance);
        var configuration = Config(("CacheEvictionHours", "5m"));
        var inner = new QueryExecutor(
            new SqlServerConnectionFactory("Server=(local);Database=master;Integrated Security=true;"),
            configService, configuration, new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
            new ResilienceService());

        var act = () => new CachingQueryExecutor(
            inner, store, new CacheHotTier(memory, NullLogger<CacheHotTier>.Instance), new CacheStateTracker(), configService,
            configuration, NullLogger<CachingQueryExecutor>.Instance);
        act.Should().NotThrow();
    }

    [Fact]
    public void CacheEvictionService_starts_when_MaxCacheSizeMB_or_CacheEvictionHours_is_not_a_number()
    {
        using var store = new liveQueriesCacheStore();
        var act = () =>
        {
            using var svc = new CacheEvictionService(store,
                Config(("MaxCacheSizeMB", "5m"), ("CacheEvictionHours", "5m")), NullLogger<CacheEvictionService>.Instance);
        };
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("ConnectionPool:MaxSize")]
    [InlineData("ConnectionPool:MaxPerServer")]
    [InlineData("ConnectionPool:MaxGlobal")]
    [InlineData("ConnectionPool:TimeoutSeconds")]
    public void SqlConnectionPoolService_starts_when_a_pool_size_is_not_a_number(string key)
    {
        var act = () =>
        {
            using var pool = new SqlConnectionPoolService(Config((key, "5m")), NullLogger<SqlConnectionPoolService>.Instance);
        };
        act.Should().NotThrow();
    }

    /// <summary>
    /// STRUCTURE (Roslyn), over a FIXED list of the files that read the six keys: every <c>GetValue</c> invocation left in
    /// them is a <c>GetValue&lt;bool&gt;</c> (bool keys are out of scope); an integer read goes through <see cref="ConfigInt"/>.
    /// It reads syntax, not characters, but only these files: a new reader in another file is not seen here.
    /// </summary>
    [Theory]
    [InlineData("Data/ConfigurationValidator.cs")]
    [InlineData("Data/QueryExecutor.cs")]
    [InlineData("Data/SqlConnectionPoolService.cs")]
    [InlineData("Data/Caching/CacheEvictionService.cs")]
    [InlineData("Data/Caching/CachingQueryExecutor.cs")]
    public void The_readers_of_the_six_keys_read_integers_through_the_tolerant_reader(string relativePath)
    {
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(Repo(relativePath.Split('/')))).GetCompilationUnitRoot();
        var offenders = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(i => i.Expression switch
            {
                MemberAccessExpressionSyntax m => m.Name,
                MemberBindingExpressionSyntax b => b.Name,
                SimpleNameSyntax s => s,
                _ => null,
            })
            .Where(n => n is not null && n.Identifier.Text == "GetValue")
            .Where(n => !(n is GenericNameSyntax g && g.TypeArgumentList.Arguments.Count == 1
                          && g.TypeArgumentList.Arguments[0].ToString() == "bool"))
            .Select(n => n!.Parent!.ToString())
            .ToList();
        offenders.Should().BeEmpty("an integer setting is read through ConfigInt so a value that is not a number reads as absent");
    }

    /// <summary>
    /// TRIPWIRE, a character scan of a .razor file (Settings has about thirty injected services, so a render test is too heavy
    /// for this lane): every integer setting the page shows is read through <see cref="ConfigInt"/> with the same default as
    /// its reader, so it renders the value the readers use instead of throwing while the page renders.
    /// </summary>
    [Fact]
    public void The_settings_page_reads_integer_settings_through_the_tolerant_reader()
    {
        var page = File.ReadAllText(Repo("Pages", "Settings.razor"));
        page.Should().NotContain("GetValue<int>");
        page.Should().NotContain("GetValue<long>");
        page.Should().Contain("ConfigInt.Read(Configuration, \"MaxCacheSizeMB\", global::SQLTriage.Data.Caching.CacheEvictionService.DefaultMaxCacheSizeMB)");
        page.Should().Contain("ConfigInt.Read(Configuration, \"CacheEvictionHours\", global::SQLTriage.Data.Caching.CacheEvictionService.DefaultEvictionHours)");
    }

    [Fact]
    public void The_value_the_settings_page_shows_for_a_value_that_is_not_a_number_is_the_readers_default()
    {
        var config = Config(("MaxCacheSizeMB", "5m"), ("CacheEvictionHours", "5m"));
        ConfigInt.Read(config, "MaxCacheSizeMB", CacheEvictionService.DefaultMaxCacheSizeMB).Should().Be(500);
        ConfigInt.Read(config, "CacheEvictionHours", CacheEvictionService.DefaultEvictionHours).Should().Be(24);
    }

    // ── every reader of one key agrees on what is a number and on the value used (fix round 1, rows 1-8) ──────────
    // The readers hold the value in a private field and expose it nowhere, so these tests read the field by reflection
    // (Field<T>, a test helper only): QueryExecutor._maxRows, CachingQueryExecutor._evictionThreshold,
    // CacheEvictionService._evictionThreshold and ._maxCacheSizeBytes, SqlConnectionPoolService._maxPerServer.

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static QueryExecutor NewQueryExecutor(IConfiguration configuration, DashboardConfigService configService) =>
        new(new SqlServerConnectionFactory("Server=(local);Database=master;Integrated Security=true;"),
            configService, configuration, new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
            new ResilienceService());

    [Theory]
    [InlineData("5m", QueryExecutor.DefaultMaxQueryRows)]
    [InlineData("250", 250)]
    public void QueryExecutor_uses_the_MaxQueryRows_value_it_reads(string value, int expected)
    {
        var executor = NewQueryExecutor(Config(("MaxQueryRows", value)), new DashboardConfigService(NullLogger<DashboardConfigService>.Instance));
        Field<int>(executor, "_maxRows").Should().Be(expected);
    }

    [Theory]
    [InlineData("0x30", 48)]   // row 3
    [InlineData("5m", 24)]     // row 5
    public void CachingQueryExecutor_uses_the_CacheEvictionHours_value_it_reads(string value, int expectedHours)
    {
        using var store = new liveQueriesCacheStore();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var configService = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance);
        var configuration = Config(("CacheEvictionHours", value));
        var executor = new CachingQueryExecutor(
            NewQueryExecutor(configuration, configService), store, new CacheHotTier(memory, NullLogger<CacheHotTier>.Instance),
            new CacheStateTracker(), configService, configuration, NullLogger<CachingQueryExecutor>.Instance);
        Field<TimeSpan>(executor, "_evictionThreshold").Should().Be(TimeSpan.FromHours(expectedHours));
    }

    [Theory]
    [InlineData("0x30", 48)]   // row 3: read through ConfigInt, as the other readers do
    [InlineData("0", 24)]      // row 4: not above 0 -> the default (this reader's own rule, unchanged)
    [InlineData("-5", 24)]     // row 4
    [InlineData("5m", 24)]     // row 5
    public void CacheEvictionService_uses_the_CacheEvictionHours_value_it_reads(string value, int expectedHours)
    {
        using var store = new liveQueriesCacheStore();
        using var svc = new CacheEvictionService(store, Config(("CacheEvictionHours", value)), NullLogger<CacheEvictionService>.Instance);
        Field<TimeSpan>(svc, "_evictionThreshold").Should().Be(TimeSpan.FromHours(expectedHours));
    }

    [Theory]
    [InlineData("99999999999", 500)]   // row 1: too big for an int is not a number
    [InlineData("2048", 2048)]         // row 2
    [InlineData("5m", 500)]
    public void CacheEvictionService_uses_the_MaxCacheSizeMB_value_it_reads(string value, int expectedMB)
    {
        using var store = new liveQueriesCacheStore();
        using var svc = new CacheEvictionService(store, Config(("MaxCacheSizeMB", value)), NullLogger<CacheEvictionService>.Instance);
        Field<long>(svc, "_maxCacheSizeBytes").Should().Be(expectedMB * 1024L * 1024L);
    }

    [Theory]
    [InlineData("MaxCacheSizeMB", "99999999999", CacheEvictionService.DefaultMaxCacheSizeMB, true)]   // row 1
    [InlineData("MaxCacheSizeMB", "2048", 2048, false)]                                               // row 2
    [InlineData("CacheEvictionHours", "0x30", 48, false)]                                             // row 3
    [InlineData("CacheEvictionHours", "5m", CacheEvictionService.DefaultEvictionHours, true)]         // row 5
    public void The_validator_and_the_settings_page_use_the_value_the_readers_use(string key, string value, int expected, bool warns)
    {
        var config = Config((key, value));
        var pageDefault = key == "MaxCacheSizeMB" ? CacheEvictionService.DefaultMaxCacheSizeMB : CacheEvictionService.DefaultEvictionHours;
        ConfigInt.Read(config, key, pageDefault).Should().Be(expected, "Settings.razor shows this read");

        var log = new WarningLog();
        var (isValid, errors) = new ConfigurationValidator(config, log).Validate();
        isValid.Should().BeTrue();
        errors.Should().NotContain(e => e.Contains(key));
        log.Warnings.Count(w => w == key + " is not a number, so SQLTriage uses " + expected).Should().Be(warns ? 1 : 0);
        log.Warnings.Should().NotContain(w => w.StartsWith(key + " is not a number", StringComparison.Ordinal) && !warns);
    }

    [Theory]
    [InlineData("16", 16)]   // row 6: MaxPerServer wins, so the warning names 16, not the default 13
    [InlineData(null, 13)]   // row 7: MaxPerServer absent
    [InlineData("abc", 13)]  // row 8: MaxPerServer not a number either
    public void The_pool_warning_names_the_per_server_cap_the_pool_uses(string? maxPerServer, int expected)
    {
        var pairs = new List<(string Key, string Value)> { ("ConnectionPool:MaxSize", "5m") };
        if (maxPerServer is not null) pairs.Add(("ConnectionPool:MaxPerServer", maxPerServer));
        var config = Config(pairs.ToArray());

        using (var pool = new SqlConnectionPoolService(config, NullLogger<SqlConnectionPoolService>.Instance))
            Field<int>(pool, "_maxPerServer").Should().Be(expected);

        var log = new WarningLog();
        new ConfigurationValidator(config, log).Validate();
        log.Warnings.Should().ContainSingle(w => w.StartsWith("ConnectionPool:MaxSize is not a number", StringComparison.Ordinal))
            .Which.Should().Be("ConnectionPool:MaxSize is not a number, so SQLTriage uses " + expected);
    }

    /// <summary>Keeps every Warning-or-worse line the validator writes.</summary>
    private sealed class WarningLog : ILogger<ConfigurationValidator>
    {
        public List<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
