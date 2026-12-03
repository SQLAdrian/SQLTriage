/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>Fix round 1, R7 and R8 (V3-09, INV-U5a-12): the refused-run copy.</summary>
public sealed class RefusedRunCopyTests
{
    [Fact]
    public void Status_line_names_every_reason_once()
    {
        Assert.Equal("Nothing was audited. Not run: A. Not run: B.",
            RefusedRunCopy.StatusLine(new[] { "Not run: A.", "Not run: B.", "Not run: A." }));
        Assert.Null(RefusedRunCopy.StatusLine(Array.Empty<string>()));
    }

    [Fact]
    public void Refusal_of_a_script_run_is_its_first_not_run_reason()
    {
        Assert.Equal("Not run: X.", RefusedRunCopy.RefusalOf(new[]
        {
            new ScriptExecutionResult { Success = true },
            new ScriptExecutionResult { NotRunReason = "Not run: X." },
        }));
        Assert.Null(RefusedRunCopy.RefusalOf(new[] { new ScriptExecutionResult { Success = false, ErrorMessage = "boom" } }));
    }
}
