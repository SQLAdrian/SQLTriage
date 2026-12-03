/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text;
using SQLTriage.Data.Services;

namespace SQLTriage.Cli;

/// <summary>
/// <c>SQLTriage.exe --collection-report --out &lt;file&gt;</c> (lane collector-cadence-and-report, 2026-11-19). Writes ONE JSON
/// file (<see cref="CollectionReportBuilder"/>, schema sqltriage-collection-report/1) about the install beside the exe:
/// what it collects unattended, how often, and how big its history stores are. It reads config\appsettings.json,
/// config\alert-definitions.json and Config\server-connections.json by path, stats the stores without opening them, starts
/// no host and writes nothing but the --out file (an existing file is overwritten). Dispatched FIRST in Program.Main, before
/// the config seeders, so a first run on a fresh folder creates nothing. Exit codes: 0 written; 2 usage (no --out, a
/// folder that does not exist, another mode switch beside it) or the file could not be written. Guards:
/// CollectionReportCommandTests, VerifyFreeBundleCommandTests.Collection_report_is_dispatched_before_the_config_seeders.
/// </summary>
internal static class CollectionReportCommand
{
    internal const string Switch = "--collection-report";
    internal const string OutSwitch = "--out";

    internal const string UsageLine =
        "usage: SQLTriage.exe --collection-report --out <file>   (writes one JSON file; an existing file is overwritten)";

    /// <summary>R3: the other mode switches; none may stand beside this one.</summary>
    private static readonly string[] OtherModes = { "--service", "--server", "--audit", "--import", "--verify-free-bundle" };

    internal static int Run(string[] args)
    {
        CliAuditHost.AttachToParentConsole();
        return Run(args, AppContext.BaseDirectory, DateTime.UtcNow, Console.Out, Console.Error);
    }

    internal static int Run(string[] args, string installDir, DateTime nowUtc, TextWriter o, TextWriter e)
    {
        if (args.FirstOrDefault(a => OtherModes.Contains(a, StringComparer.OrdinalIgnoreCase)) is { } other)
        {
            e.WriteLine($"collection-report ERROR: {Switch} runs alone; remove {other}.");
            e.WriteLine(UsageLine);
            return 2;
        }

        var i = Array.FindIndex(args, a => a.Equals(OutSwitch, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            e.WriteLine($"collection-report ERROR: {OutSwitch} <file> is required.");
            e.WriteLine(UsageLine);
            return 2;
        }

        string outPath;
        try { outPath = Path.GetFullPath(args[i + 1]); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            e.WriteLine($"collection-report ERROR: {OutSwitch} is not a file path.");
            e.WriteLine(UsageLine);
            return 2;
        }

        var folder = Path.GetDirectoryName(outPath);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            e.WriteLine($"collection-report ERROR: the folder of {outPath} does not exist; nothing was written.");
            e.WriteLine(UsageLine);
            return 2;
        }

        var json = CollectionReportBuilder.ToJson(CollectionReportBuilder.ForInstall(installDir, nowUtc));
        try
        {
            File.WriteAllText(outPath, json, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // A fixed sentence, never the exception's own text (DataExceptionTextCensusTests).
            e.WriteLine($"collection-report ERROR: could not write {outPath}; check the folder's permissions and that no program holds the file.");
            return 2;
        }

        o.WriteLine($"collection-report OK: wrote {outPath}");
        return 0;
    }
}
