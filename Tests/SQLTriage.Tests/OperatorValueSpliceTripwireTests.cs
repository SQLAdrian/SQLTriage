/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.IO;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// TRIPWIRE, not the guarantee (generation rule 2b): a CHARACTER scan of the two page sources for <c>.Replace(</c>.
/// Formatting can defeat it (a line-wrapped <c>.Replace\n(</c>, a helper in another file). The guarantee for INV-8a
/// (lane service-first-u8) is the structural IL census <c>OperatorValueSpliceCensusTests</c>; this only makes the
/// commonest regression, a string splice re-added to either page, loud at the source line on both profiles.
/// </summary>
public sealed class OperatorValueSpliceTripwireTests
{
    [Theory]
    [InlineData("Pages/BestPractice.razor")]
    [InlineData("Pages/ScheduledTasks.razor")]
    public void Page_source_contains_no_Replace_call(string relative)
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, relative);
        File.Exists(path).Should().BeTrue($"{relative} must exist for this tripwire to mean anything");
        var hits = File.ReadAllLines(path)
            .Select((line, i) => (line, n: i + 1))
            .Where(x => x.line.Contains(".Replace("))
            .Select(x => $"{relative}:{x.n}: {x.line.Trim()}")
            .ToList();
        hits.Should().BeEmpty("an operator value must reach the server as a bound parameter, never by splicing it into the " +
            "script text (INV-8a; the IL census is OperatorValueSpliceCensusTests). Hits:\n" + string.Join("\n", hits));
    }
}
