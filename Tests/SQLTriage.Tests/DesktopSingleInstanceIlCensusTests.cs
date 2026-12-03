/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-4 (lane desktop-service-folder-hang, 2026-10-09), the IL halves. STRUCTURE, not characters: call instructions
/// resolved to their methods through <see cref="U3IlGraph"/>, and their offsets in <c>Program.Main</c>.
/// (1) The audit-log append lock and the desktop guard both call <see cref="InstallFolderKey.Of"/> and neither hashes
/// a folder itself. (2) In <c>Program.Main</c> every headless host call (<c>WindowsServiceHost.Run</c>,
/// <c>CliAuditHost.Run</c>, <c>CliImportHost.Run</c> where compiled) precedes the one
/// <see cref="DesktopSingleInstance.ClaimOrSignal"/> call, which precedes the one <c>new App()</c>. The order is read
/// from IL offsets: Roslyn lays the if / else-if chain out in source order and each headless branch exits, so a claim
/// after every headless call is reached only on the GUI path. Pins no number (one site, an order). The behaviour halves
/// are in <c>DesktopSingleInstanceTests</c>.
/// </summary>
// Lane desktop-service-folder-hang (INV-4, INV-5), 2026-10-09: two IL censuses through U3IlGraph.
[PinsNoProductNumber("pins no number: asserts that the audit lock and the desktop guard each call InstallFolderKey.Of and no SHA256 "
    + "API, and that in Program.Main every headless host call precedes the one ClaimOrSignal call, which precedes "
    + "the one new App() (named sites and an order, never a total). Nothing frozen, nothing to invalidate.")]
public sealed class DesktopSingleInstanceIlCensusTests
{
    private readonly ITestOutputHelper _out;
    public DesktopSingleInstanceIlCensusTests(ITestOutputHelper output) => _out = output;

    private static U3IlGraph G => U3IlGraph.Product();

    [Fact]
    public void Both_folder_keyed_names_come_from_the_one_shared_hash()
    {
        // STRUCTURE: the audit lock and the desktop guard each CALL InstallFolderKey.Of, and neither (nor anything
        // else in the product but InstallFolderKey itself) calls SHA256.HashData to make a folder key of its own.
        var audit = typeof(SQLTriage.Data.AuditLogService).GetMethod("TryCreateAppendMutex",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var name = typeof(DesktopSingleInstance).GetMethod(nameof(DesktopSingleInstance.MutexName),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var m in new MethodBase[] { audit, name })
        {
            var calls = G.BodyCalls(m).ToList();
            Assert.Contains(calls, c => c.Callee.DeclaringType == typeof(InstallFolderKey) && c.Callee.Name == nameof(InstallFolderKey.Of));
            Assert.DoesNotContain(calls, c => c.Callee.DeclaringType == typeof(SHA256));
        }
    }

    [Fact]
    public void Program_Main_claims_after_every_headless_branch_and_before_new_App()
    {
        var main = typeof(SQLTriage.Program).GetMethod("Main", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var calls = G.CallsOf(main);

        var claims = calls.Where(c => c.Callee.DeclaringType == typeof(DesktopSingleInstance)
                                      && c.Callee.Name == nameof(DesktopSingleInstance.ClaimOrSignal)).ToList();
        Assert.NotEmpty(claims);

        var headless = calls.Where(c => c.Callee.Name == "Run" && c.Callee.DeclaringType is { } t
                                        && (t.Name == "WindowsServiceHost" || t.Name == "CliAuditHost" || t.Name == "CliImportHost"))
            .ToList();
        foreach (var h in headless) _out.WriteLine($"headless {h.Callee.DeclaringType!.Name}.Run at IL_{h.Offset:X4}");
        Assert.Contains(headless, h => h.Callee.DeclaringType!.Name == "WindowsServiceHost"); // --service / --server
        Assert.Contains(headless, h => h.Callee.DeclaringType!.Name == "CliAuditHost");       // --audit
        var newApp = calls.Where(c => c.Callee is ConstructorInfo && c.Callee.DeclaringType == typeof(SQLTriage.App)).ToList();
        Assert.True(newApp.Count == 1, $"Program.Main constructs App at {newApp.Count} sites, expected one");
        _out.WriteLine($"new App() at IL_{newApp[0].Offset:X4}");

        // Order first (so a misplaced claim fails here, not on the count), then exactly one claim.
        foreach (var claim in claims.Select(c => c.Offset))
        {
            _out.WriteLine($"claim at IL_{claim:X4}");
            Assert.All(headless, h => Assert.True(h.Offset < claim,
                $"{h.Callee.DeclaringType!.Name}.Run (IL_{h.Offset:X4}) sits after the claim (IL_{claim:X4}): a headless mode would be counted"));
            Assert.True(claim < newApp[0].Offset, $"the single-instance claim (IL_{claim:X4}) must run before new App()");
        }
        Assert.True(claims.Count == 1, $"Program.Main claims at {claims.Count} sites, expected one");
    }
}
