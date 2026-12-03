/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-1 (lane errorcatalog-fate): the product assembly contains no type whose name contains
/// <c>ErrorCatalog</c>, and <see cref="FixHints"/> is the only error-to-fix table.
///
/// This is a tripwire on type names: it catches the old catalogue coming back under its old name, not a second table under a new name.
/// </summary>
public class SingleFixTableCensusTests
{
    private static IReadOnlyList<Type> ProductTypes(Assembly asm)
    {
        try
        {
            return asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t != null).ToArray()!;
        }
    }

    [Fact]
    public void Product_assembly_contains_no_ErrorCatalog_type()
    {
        var productAssembly = typeof(SQLTriage.Data.Services.FixHints).Assembly;
        var types = ProductTypes(productAssembly);

        Assert.NotEmpty(types);
        Assert.Contains(typeof(SQLTriage.Data.Services.FixHints), types);

        // A tripwire on type names: it catches the old catalogue coming back under its old name, not a second table under a new name.
        var offenders = types
            .Where(t => t.Name.Contains("ErrorCatalog", StringComparison.OrdinalIgnoreCase))
            .Select(t => t.FullName ?? t.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "The product assembly must contain no ErrorCatalog type (FixHints is the one error-to-fix table): "
            + string.Join(", ", offenders));
        Assert.Empty(offenders);
    }
}
