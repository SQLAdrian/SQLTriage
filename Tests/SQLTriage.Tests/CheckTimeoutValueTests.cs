/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// GAP-5 and NOTE-A (lane bundle-client-reported-sqltriage-bugs): a QueryTimeoutSeconds that is not a number reads as absent
/// everywhere and does not stop the app; the Settings help says what a panel really does with the value.
/// </summary>
public class CheckTimeoutValueTests
{
    private static IConfiguration Config(string? value)
    {
        var values = new Dictionary<string, string?>();
        if (value is not null) values[CheckTimeout.ConfigKey] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static string Repo(params string[] parts) => Path.Combine(new[] { RawPassedScan.RepoRoot().FullName }.Concat(parts).ToArray());

    [Theory]
    [InlineData("5m", CheckTimeout.DefaultSeconds)]
    [InlineData("-5", CheckTimeout.DefaultSeconds)]
    [InlineData("0", CheckTimeout.DefaultSeconds)]
    [InlineData(null, CheckTimeout.DefaultSeconds)]
    [InlineData("45", 45)]
    [InlineData("10", 10)]
    public void A_panel_reads_a_usable_value_or_the_default(string? value, int expected) =>
        CheckTimeout.PanelSeconds(Config(value)).Should().Be(expected);

    [Theory]
    [InlineData("5m", CheckTimeout.DefaultSeconds)]
    [InlineData("-5", CheckTimeout.FloorSeconds)]
    [InlineData("0", CheckTimeout.FloorSeconds)]
    [InlineData("45", 45)]
    public void A_check_reads_a_usable_value_or_its_floor(string value, int expected) =>
        CheckTimeout.Resolve(Config(value)).Should().Be(expected);

    [Fact]
    public void A_value_that_is_not_a_number_does_not_fail_validation_and_is_reported_as_unreadable()
    {
        var (isValid, errors) = new ConfigurationValidator(Config("5m"), NullLogger<ConfigurationValidator>.Instance).Validate();
        errors.Should().NotContain(e => e.Contains(CheckTimeout.ConfigKey));
        isValid.Should().BeTrue();
        CheckTimeout.ConfiguredSeconds(Config("5m"), out var unreadable);
        unreadable.Should().BeTrue();
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("0")]
    [InlineData("3601")]
    public void A_number_out_of_range_is_still_a_validation_error_and_does_not_throw(string value)
    {
        var (isValid, errors) = new ConfigurationValidator(Config(value), NullLogger<ConfigurationValidator>.Instance).Validate();
        isValid.Should().BeFalse();
        errors.Should().Contain(e => e.Contains(CheckTimeout.ConfigKey));
    }

    /// <summary>STRUCTURE (Roslyn): the panel path reads the value through the one tolerant reader, and no literal key is left.</summary>
    [Fact]
    public void The_panel_path_reads_the_value_through_the_tolerant_reader()
    {
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(Repo("Data", "QueryExecutor.cs"))).GetCompilationUnitRoot();
        root.DescendantNodes().OfType<LiteralExpressionSyntax>().Where(l => l.Token.ValueText == CheckTimeout.ConfigKey).Should().BeEmpty();
        root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Any(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: nameof(CheckTimeout.PanelSeconds) }).Should().BeTrue();
    }

    /// <summary>TRIPWIRE, a character scan of a .razor file: the help must not claim the value leaves panels alone.</summary>
    [Fact]
    public void The_settings_help_says_what_a_panel_does_with_the_value()
    {
        var page = File.ReadAllText(Repo("Pages", "Settings.razor"));
        page.Should().NotContain("does not change dashboard panels");
        page.Should().Contain("Dashboard panels read it too, and each panel query also stops at 30 seconds");
    }

    /// <summary>TRIPWIRE, a character scan of a .razor file: the page shows the number the readers use, not the raw text.</summary>
    [Fact]
    public void The_settings_page_shows_what_the_readers_use()
    {
        var page = File.ReadAllText(Repo("Pages", "Settings.razor"));
        page.Should().Contain("@(CheckTimeout.ConfiguredSeconds(Configuration, out _))");
        page.Should().NotContain("Configuration[\"QueryTimeoutSeconds\"]");
    }
}
