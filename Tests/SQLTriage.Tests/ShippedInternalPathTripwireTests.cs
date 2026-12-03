/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Guard for lane <c>shipped-css-comment-names-internal-path</c> (a client 0.99.5 kit gate note N4):
/// no shipped text file in a SQLTriage release kit may name an internal <c>C:\temp</c>,
/// <c>C:\GitHub</c>, developer user profile, or lane path.
///
/// <para><b>SCOPE AND HONESTY: this class is a tripwire on text.</b> Its file enumerator combines
/// the accepted release baseline (<c>tools/release-baselines/full-win-x64-entries.txt</c>, mapped
/// fail-closed to repo sources), <c>Directory.EnumerateFiles</c> walks over <c>wwwroot</c> and
/// Razor isolated stylesheets, and <c>XDocument.Load</c> over <c>SQLTriage.csproj</c>. Its content
/// check, however, is a line-by-line character regex scan - a tripwire on text, NOT a structural
/// guarantee against split, encoded, compiled-binary, or runtime-assembled strings. Release-time
/// generated and third-party text entries inside the built <c>.zip</c> are scanned with the same
/// rules by <c>tools/verify-release-archive.ps1</c>.</para>
/// </summary>
public sealed class ShippedInternalPathTripwireTests
{
    private const string PinnedDmaExemptionRepoPath = "scripts/SQLDBA.ORG.sp_triage.sql";
    private const string PinnedDmaExemptionSubstring = @"C:\Temp\DMA\AssessmentReport_";
    private const string DriveTempRuleName = "internal-path:drive-temp";

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".css", ".js", ".mjs", ".html", ".htm", ".json", ".sql",
        ".ps1", ".psm1", ".psd1", ".cmd", ".bat", ".sh",
        ".md", ".txt", ".xml", ".config", ".svg", ".csv", ".yml", ".yaml",
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".ico", ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".dll", ".exe", ".pdb", ".dat",
    };

    private static readonly HashSet<string> GeneratedOrVendorBaselineEntries = new(StringComparer.Ordinal)
    {
        "wwwroot/SQLTriage.styles.css",
        "SQLTriage.staticwebassets.endpoints.json",
        "BlazorHybridBridge.xml",
        "LatoFont/OFL.txt",
        "sbom.cdx.json",
    };

    private const RegexOptions RuleRegexOptions = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly Regex UrlStripRegex = new(
        @"https?://[^\s""'<>()]+",
        RuleRegexOptions);

    private static readonly (string Rule, string Pattern, Regex Regex)[] InternalPathRules =
    {
        (
            DriveTempRuleName,
            @"(?<![A-Za-z0-9_])[A-Za-z]:[/\\]+temp(?:[/\\]|(?![A-Za-z0-9_]))",
            new Regex(@"(?<![A-Za-z0-9_])[A-Za-z]:[/\\]+temp(?:[/\\]|(?![A-Za-z0-9_]))", RuleRegexOptions)
        ),
        (
            "internal-path:drive-dev-tree",
            @"(?<![A-Za-z0-9_])[A-Za-z]:[/\\]+(?:GitHub|lanes|ClaudeBuildFolder)(?:[/\\]|(?![A-Za-z0-9_]))",
            new Regex(@"(?<![A-Za-z0-9_])[A-Za-z]:[/\\]+(?:GitHub|lanes|ClaudeBuildFolder)(?:[/\\]|(?![A-Za-z0-9_]))", RuleRegexOptions)
        ),
        (
            "internal-path:drive-user-profile",
            @"(?<![A-Za-z0-9_])[A-Za-z]:[/\\]+Users[/\\]+(?!you(?:[/\\]|(?![A-Za-z0-9_]))|Public(?:[/\\]|(?![A-Za-z0-9_]))|Default(?:[/\\]|(?![A-Za-z0-9_]))|<)[^\s""'`<>|*?/\\]+",
            new Regex(@"(?<![A-Za-z0-9_])[A-Za-z]:[/\\]+Users[/\\]+(?!you(?:[/\\]|(?![A-Za-z0-9_]))|Public(?:[/\\]|(?![A-Za-z0-9_]))|Default(?:[/\\]|(?![A-Za-z0-9_]))|<)[^\s""'`<>|*?/\\]+", RuleRegexOptions)
        ),
        (
            "internal-path:posix-or-lane-path",
            @"(?:^|[\s""'`=(])(?:/GitHub/|/lanes/|\\+lanes\\+|/tmp/|/Users/|/home/)",
            new Regex(@"(?:^|[\s""'`=(])(?:/GitHub/|/lanes/|\\+lanes\\+|/tmp/|/Users/|/home/)", RuleRegexOptions)
        ),
    };

    [Fact]
    public void ShippedTextFiles_ContainNoInternalPaths()
    {
        var repoRoot = FindRepoRoot();
        var filesToScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Fail-closed mapping of every entry in tools/release-baselines/full-win-x64-entries.txt,
        //    plus compressed-sibling verification for every .br and .gz asset.
        var baselinePath = Path.Combine(repoRoot, "tools", "release-baselines", "full-win-x64-entries.txt");
        Assert.True(File.Exists(baselinePath), $"Expected release baseline at {baselinePath}");

        var baselineEntries = File.ReadAllLines(baselinePath, Encoding.UTF8)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();
        Assert.NotEmpty(baselineEntries);

        var baselineSet = new HashSet<string>(baselineEntries, StringComparer.Ordinal);
        var missingCompressedSiblings = new List<string>();
        var baselineMappingErrors = new List<string>();

        foreach (var entry in baselineEntries)
        {
            if (entry.EndsWith('/'))
                continue;

            if (entry.EndsWith(".br", StringComparison.OrdinalIgnoreCase)
                || entry.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                var uncompressedSibling = entry[..^3];
                if (!baselineSet.Contains(uncompressedSibling))
                    missingCompressedSiblings.Add($"{entry} (missing uncompressed sibling {uncompressedSibling})");
                continue;
            }

            var ext = Path.GetExtension(entry);
            if (BinaryExtensions.Contains(ext))
                continue;

            if (!TextExtensions.Contains(ext))
            {
                baselineMappingErrors.Add($"{entry}: unclassified extension '{ext}' (classify in TextExtensions or BinaryExtensions)");
                continue;
            }

            if (IsGeneratedOrVendorBaselineEntry(entry))
            {
                var candidate = Path.Combine(repoRoot, entry.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate))
                    filesToScan.Add(entry);
                continue;
            }

            var mappedRel = MapBaselineTextEntryToRepoPath(entry);
            var mappedFull = Path.Combine(repoRoot, mappedRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(mappedFull))
            {
                baselineMappingErrors.Add($"{entry} -> {mappedRel} (mapped repo source file does not exist)");
                continue;
            }

            filesToScan.Add(mappedRel);
        }

        Assert.True(
            missingCompressedSiblings.Count == 0,
            "Every .br/.gz entry in full-win-x64-entries.txt must have an uncompressed sibling entry:"
            + Environment.NewLine + string.Join(Environment.NewLine, missingCompressedSiblings));

        Assert.True(
            baselineMappingErrors.Count == 0,
            "Every shipped text entry in full-win-x64-entries.txt must map fail-closed to an existing repo source file:"
            + Environment.NewLine + string.Join(Environment.NewLine, baselineMappingErrors));

        // Explicit standalone helper script shipped beside installer docs.
        var webviewScript = Path.Combine(repoRoot, "install-webview2.ps1");
        Assert.True(File.Exists(webviewScript), $"Expected {webviewScript} to exist");
        filesToScan.Add("install-webview2.ps1");

        // 2. Directory.EnumerateFiles sweeps over wwwroot/** and Razor isolated CSS files.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "wwwroot"), "*", SearchOption.AllDirectories))
        {
            if (TextExtensions.Contains(Path.GetExtension(file)))
                filesToScan.Add(ToRepoRelative(repoRoot, file));
        }

        foreach (var razorFolder in new[] { "Pages", "Components" })
        {
            var folderPath = Path.Combine(repoRoot, razorFolder);
            if (!Directory.Exists(folderPath))
                continue;

            foreach (var cssFile in Directory.EnumerateFiles(folderPath, "*.razor.css", SearchOption.AllDirectories))
                filesToScan.Add(ToRepoRelative(repoRoot, cssFile));
        }

        // 3. EmbeddedResource and copied Content/None text items from SQLTriage.csproj.
        foreach (var csprojRel in CollectCsprojTextFiles(repoRoot))
            filesToScan.Add(csprojRel);

        // Liveness and canonical membership floors (no exact file-count pin).
        Assert.True(
            filesToScan.Count >= 100,
            $"Expected at least 100 shipped text source files in scan set, found {filesToScan.Count}.");
        Assert.Contains("wwwroot/css/qp.css", filesToScan);
        Assert.Contains("tools/Deploy-SQLTriageService.ps1", filesToScan);
        Assert.Contains("tools/Update-SQLTriage.ps1", filesToScan);
        Assert.Contains(PinnedDmaExemptionRepoPath, filesToScan);
        Assert.Contains("Data/Services/Portal/Export/identity_manifest.sql", filesToScan);
        Assert.Contains("install-webview2.ps1", filesToScan);

        var violations = new List<string>();
        var exemptionHits = 0;

        foreach (var rel in filesToScan.OrderBy(p => p, StringComparer.Ordinal))
        {
            var fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            var lines = File.ReadAllLines(fullPath);
            ScanLines(rel, lines, violations, ref exemptionHits);
        }

        Assert.Equal(1, exemptionHits);
        Assert.True(
            violations.Count == 0,
            "Shipped text files must not name internal build-box or lane paths:"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void InternalPathClassifier_FlagsInternalPaths_AndAllowsCustomerExamples()
    {
        var mustFlag = new[]
        {
            "   L6821-L7324 (cluster B). Planner: C:/temp/d1-qp-planner.py.",
            @"# 2026-09-10 (D3): this used to be C:\temp, which has NO BACKUP",
            @"C:\GitHub\SQLTriage-dev\Program.cs",
            @"C:\GitHub\lanes\foo-dev",
            @"C:\ClaudeBuildFolder\bin",
            @"C:\Users\afsul\AppData",
            "/lanes/foo-dev/bar",
            "/tmp/repro.sql",
        };

        foreach (var sample in mustFlag)
        {
            var hits = ClassifyLine(sample);
            Assert.True(hits.Count > 0, $"Expected classifier to flag internal path specimen: {sample}");
        }

        var mustAllow = new[]
        {
            @"D:\Backup\AdventureWorks.bak",
            @"C:\Program Files\SQLTriage",
            @"C:\SQLTriage-Service\Logs",
            @"C:\MyEmergencyFile.dat",
            @"C:\Tempest\Data.mdf",
            @"C:\Templates\Report.rdl",
            @"C:\Users\Public\Documents",
            @"C:\Users\you\Downloads",
            @"C:\Users\<user>\AppData",
            "https://github.com/example/repo/blob/main/tmp/file.txt",
        };

        foreach (var sample in mustAllow)
        {
            var hits = ClassifyLine(sample);
            Assert.True(
                hits.Count == 0,
                $"Expected classifier to allow customer/doc specimen '{sample}', got: {string.Join(", ", hits)}");
        }

        // Exemption applies ONLY to scripts/SQLDBA.ORG.sp_triage.sql on the DMA example line.
        var dmaLine = new[] { @"+ 'C:\Temp\DMA\AssessmentReport_' + @ThisServer + '.csv'" };
        var qpViolations = new List<string>();
        var qpExempt = 0;
        ScanLines("wwwroot/css/qp.css", dmaLine, qpViolations, ref qpExempt);
        Assert.Single(qpViolations);
        Assert.Equal(0, qpExempt);

        var spTriageViolations = new List<string>();
        var spTriageExempt = 0;
        ScanLines(PinnedDmaExemptionRepoPath, dmaLine, spTriageViolations, ref spTriageExempt);
        Assert.Empty(spTriageViolations);
        Assert.Equal(1, spTriageExempt);
    }

    [Fact]
    public void VerifyReleaseArchiveScript_KeepsTextContentScanArmedAndAligned()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "tools", "verify-release-archive.ps1");
        var script = File.ReadAllText(scriptPath, Encoding.UTF8);

        Assert.Contains("$scanArchiveTextContent = $true", script, StringComparison.Ordinal);
        Assert.DoesNotContain("$scanArchiveTextContent = $false", script, StringComparison.Ordinal);
        Assert.Contains("tripwire on text", script, StringComparison.OrdinalIgnoreCase);

        var writeBaselineIndex = script.IndexOf("if ($WriteBaseline)", StringComparison.Ordinal);
        Assert.True(writeBaselineIndex > 0, "Expected tools/verify-release-archive.ps1 to contain 'if ($WriteBaseline)'.");

        var beforeWriteBaseline = script[..writeBaselineIndex];
        Assert.Contains("$scanArchiveTextContent = $true", beforeWriteBaseline, StringComparison.Ordinal);
        Assert.Contains("GZipStream", beforeWriteBaseline, StringComparison.Ordinal);
        Assert.Contains("internal-path", beforeWriteBaseline, StringComparison.Ordinal);
        Assert.Contains(PinnedDmaExemptionSubstring, beforeWriteBaseline, StringComparison.Ordinal);

        foreach (var (rule, _, _) in InternalPathRules)
            Assert.Contains(rule, beforeWriteBaseline, StringComparison.Ordinal);

        // Exercise in-memory ZipArchive scanning (including a .gz compressed text entry).
        using (var badStream = new MemoryStream())
        {
            using (var zip = new ZipArchive(badStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipTextEntry(zip, "wwwroot/css/qp.css", "/* Planner: C:/temp/d1-qp-planner.py. */");
                WriteZipGzipEntry(zip, "wwwroot/scripts/app.js.gz", "// source: C:\\GitHub\\lanes\\foo-dev");
            }

            badStream.Position = 0;
            using var readZip = new ZipArchive(badStream, ZipArchiveMode.Read);
            var badHits = ScanZipArchive(readZip);
            Assert.Contains(badHits, h => h.Contains("wwwroot/css/qp.css:1", StringComparison.Ordinal) && h.Contains("internal-path:drive-temp", StringComparison.Ordinal));
            Assert.Contains(badHits, h => h.Contains("wwwroot/scripts/app.js.gz:1", StringComparison.Ordinal) && h.Contains("internal-path:drive-dev-tree", StringComparison.Ordinal));
        }

        using (var cleanStream = new MemoryStream())
        {
            using (var zip = new ZipArchive(cleanStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipTextEntry(zip, "wwwroot/css/qp.css", "   L6821-L7324 (cluster B).");
                WriteZipTextEntry(zip, "Install-SQLTriage.ps1", "# a scratch folder with NO BACKUP");
                WriteZipTextEntry(zip, PinnedDmaExemptionRepoPath, @"+ 'C:\Temp\DMA\AssessmentReport_' + @ThisServer");
            }

            cleanStream.Position = 0;
            using var readZip = new ZipArchive(cleanStream, ZipArchiveMode.Read);
            var cleanHits = ScanZipArchive(readZip);
            Assert.Empty(cleanHits);
        }
    }

    /// <summary>
    /// Runs the real script on real zips. Each baseline lists its zip's own entries, so the entry-set diff
    /// finds no addition and exit 1 can only come from the hazard floor.
    /// </summary>
    [Fact]
    public void VerifyReleaseArchiveScript_WhenRun_RefusesAPlantedInternalPath_AndPassesACleanZip()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sqlt-archive-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var plantedZip = Path.Combine(dir, "planted.zip");
            using (var stream = File.Create(plantedZip))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteZipTextEntry(zip, "wwwroot/css/qp.css", "/* Planner: C:/temp/d1-qp-planner.py. */");
                WriteZipGzipEntry(zip, "wwwroot/scripts/app.js.gz", "// source: C:\\GitHub\\lanes\\foo-dev");
            }

            var (plantedExit, plantedOutput) = RunVerifyReleaseArchive(
                dir, plantedZip, "wwwroot/css/qp.css", "wwwroot/scripts/app.js.gz");

            Assert.True(plantedExit == 1, $"Expected exit 1 on a planted internal path, got {plantedExit}:{Environment.NewLine}{plantedOutput}");
            Assert.Contains("HAZARD", plantedOutput, StringComparison.Ordinal);
            Assert.Contains("internal-path:drive-temp", plantedOutput, StringComparison.Ordinal);
            Assert.Contains("internal-path:drive-dev-tree", plantedOutput, StringComparison.Ordinal);

            var cleanZip = Path.Combine(dir, "clean.zip");
            using (var stream = File.Create(cleanZip))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteZipTextEntry(zip, "wwwroot/css/qp.css", "   L6821-L7324 (cluster B).");
                WriteZipTextEntry(zip, PinnedDmaExemptionRepoPath, @"+ 'C:\Temp\DMA\AssessmentReport_' + @ThisServer");
            }

            var (cleanExit, cleanOutput) = RunVerifyReleaseArchive(
                dir, cleanZip, "wwwroot/css/qp.css", PinnedDmaExemptionRepoPath);

            Assert.True(cleanExit == 0, $"Expected exit 0 on a clean zip, got {cleanExit}:{Environment.NewLine}{cleanOutput}");
            Assert.DoesNotContain("HAZARD", cleanOutput, StringComparison.Ordinal);
            Assert.Contains("ARCHIVE GATE PASSED", cleanOutput, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static (int ExitCode, string Output) RunVerifyReleaseArchive(string dir, string zipPath, params string[] baselineEntries)
    {
        var baseline = zipPath + ".baseline.txt";
        File.WriteAllLines(baseline, baselineEntries, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var script = Path.Combine(FindRepoRoot(), "tools", "verify-release-archive.ps1");
        Assert.True(File.Exists(script), "the archive gate is missing: " + script);

        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-ArchivePath");
        psi.ArgumentList.Add(zipPath);
        psi.ArgumentList.Add("-BaselineManifest");
        psi.ArgumentList.Add(baseline);
        var run = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(120), "the archive gate");
        return (run.ExitCode, run.Output);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SQLTriage.sln")))
                return dir.FullName;
        }

        throw new InvalidOperationException(
            "Could not locate repo root (SQLTriage.sln) above " + AppContext.BaseDirectory);
    }

    private static string ToRepoRelative(string repoRoot, string fullPath) =>
        Path.GetRelativePath(repoRoot, fullPath).Replace('\\', '/');

    private static bool IsGeneratedOrVendorBaselineEntry(string entry) =>
        entry.StartsWith("wwwroot/_content/", StringComparison.Ordinal)
        || entry.StartsWith("wwwroot/_framework/", StringComparison.Ordinal)
        || GeneratedOrVendorBaselineEntries.Contains(entry);

    private static string MapBaselineTextEntryToRepoPath(string entry)
    {
        if (string.Equals(entry, "Install-SQLTriage.ps1", StringComparison.Ordinal))
            return "tools/Deploy-SQLTriageService.ps1";
        if (string.Equals(entry, "Update-SQLTriage.ps1", StringComparison.Ordinal))
            return "tools/Update-SQLTriage.ps1";
        if (string.Equals(entry, "scripts/identity_manifest.sql", StringComparison.Ordinal))
            return "Data/Services/Portal/Export/identity_manifest.sql";
        if (entry.StartsWith("BPScripts.default/", StringComparison.Ordinal))
            return "BPScripts/" + entry["BPScripts.default/".Length..];
        if (entry.StartsWith("config.default/", StringComparison.Ordinal))
            return "Config/" + entry["config.default/".Length..];
        if (entry.StartsWith("config/", StringComparison.Ordinal))
            return "Config/" + entry["config/".Length..];
        if (entry.StartsWith("docs.default/", StringComparison.Ordinal))
            return "docs/" + entry["docs.default/".Length..];

        return entry;
    }

    private static IEnumerable<string> CollectCsprojTextFiles(string repoRoot)
    {
        var csprojPath = Path.Combine(repoRoot, "SQLTriage.csproj");
        var doc = XDocument.Load(csprojPath);
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in doc.Descendants())
        {
            var localName = element.Name.LocalName;
            if (localName is not ("EmbeddedResource" or "Content" or "None"))
                continue;

            var spec = element.Attribute("Include")?.Value ?? element.Attribute("Update")?.Value;
            if (string.IsNullOrWhiteSpace(spec) || spec.Contains("$(", StringComparison.Ordinal))
                continue;

            var isShippedOrEmbedded = string.Equals(localName, "EmbeddedResource", StringComparison.Ordinal)
                                      || HasCopyMetadata(element, "CopyToOutputDirectory")
                                      || HasCopyMetadata(element, "CopyToPublishDirectory");
            if (!isShippedOrEmbedded)
                continue;

            var excludePrefixes = ParseExcludePrefixes(element.Attribute("Exclude")?.Value);

            foreach (var rawPart in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalized = rawPart.Replace('\\', '/');
                if (normalized.Contains('*') || normalized.Contains('?'))
                {
                    foreach (var expanded in ExpandRepoGlob(repoRoot, normalized))
                    {
                        if (!IsExcludedByPrefix(expanded, excludePrefixes))
                            results.Add(expanded);
                    }
                }
                else
                {
                    var full = Path.Combine(repoRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(full)
                        && TextExtensions.Contains(Path.GetExtension(full))
                        && !IsExcludedByPrefix(normalized, excludePrefixes))
                    {
                        results.Add(ToRepoRelative(repoRoot, full));
                    }
                }
            }
        }

        return results;
    }

    private static bool HasCopyMetadata(XElement element, string metadataName)
    {
        var value = element.Attribute(metadataName)?.Value
                    ?? element.Elements().FirstOrDefault(e => e.Name.LocalName == metadataName)?.Value;
        return !string.IsNullOrWhiteSpace(value)
               && !string.Equals(value.Trim(), "Never", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> ParseExcludePrefixes(string? excludeRaw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(excludeRaw))
            return list;

        foreach (var part in excludeRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var norm = part.Replace('\\', '/').TrimEnd('*', '/');
            if (norm.Length > 0)
                list.Add(norm + "/");
        }

        return list;
    }

    private static bool IsExcludedByPrefix(string repoRelPath, List<string> excludePrefixes) =>
        excludePrefixes.Any(prefix => repoRelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> ExpandRepoGlob(string repoRoot, string glob)
    {
        var wildcardIndex = glob.IndexOfAny(new[] { '*', '?' });
        var prefix = wildcardIndex >= 0 ? glob[..wildcardIndex] : glob;
        var lastSlash = prefix.LastIndexOf('/');
        var baseRel = lastSlash >= 0 ? prefix[..lastSlash] : string.Empty;
        var baseDir = string.IsNullOrEmpty(baseRel)
            ? repoRoot
            : Path.Combine(repoRoot, baseRel.Replace('/', Path.DirectorySeparatorChar));

        if (!Directory.Exists(baseDir))
            yield break;

        var regexPattern = "^" + Regex.Escape(glob)
            .Replace(@"\*\*/", "(?:.+/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]") + "$";
        var matcher = new Regex(regexPattern, RegexOptions.IgnoreCase);

        foreach (var file in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories))
        {
            if (!TextExtensions.Contains(Path.GetExtension(file)))
                continue;

            var rel = ToRepoRelative(repoRoot, file);
            if (matcher.IsMatch(rel))
                yield return rel;
        }
    }

    private static IReadOnlyList<string> ClassifyLine(string line)
    {
        var scrubbed = UrlStripRegex.Replace(line, string.Empty);
        var hits = new List<string>();

        foreach (var (rule, _, regex) in InternalPathRules)
        {
            if (regex.IsMatch(scrubbed))
                hits.Add(rule);
        }

        return hits;
    }

    private static void ScanLines(
        string effectiveRelPath,
        IReadOnlyList<string> lines,
        List<string> violations,
        ref int exemptionHits,
        string? displayPath = null)
    {
        var reportPath = displayPath ?? effectiveRelPath;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var hits = ClassifyLine(line);
            if (hits.Count == 0)
                continue;

            foreach (var rule in hits)
            {
                if (string.Equals(rule, DriveTempRuleName, StringComparison.Ordinal)
                    && string.Equals(effectiveRelPath, PinnedDmaExemptionRepoPath, StringComparison.Ordinal)
                    && line.Contains(PinnedDmaExemptionSubstring, StringComparison.OrdinalIgnoreCase))
                {
                    exemptionHits++;
                    continue;
                }

                var trimmed = line.Trim();
                if (trimmed.Length > 160)
                    trimmed = trimmed[..160] + "...";

                violations.Add($"{reportPath}:{i + 1} [{rule}] {trimmed}");
            }
        }
    }

    private static IReadOnlyList<string> ScanZipArchive(ZipArchive archive)
    {
        var violations = new List<string>();
        var ignoredExemptions = 0;

        foreach (var entry in archive.Entries)
        {
            var rel = entry.FullName.Replace('\\', '/');
            if (rel.EndsWith('/'))
                continue;

            var isGzip = rel.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
            var effectiveRel = isGzip ? rel[..^3] : rel;
            var ext = Path.GetExtension(effectiveRel);
            if (string.IsNullOrEmpty(ext) || !TextExtensions.Contains(ext))
                continue;

            string text;
            using (var raw = entry.Open())
            {
                if (isGzip)
                {
                    using var gz = new GZipStream(raw, CompressionMode.Decompress);
                    using var reader = new StreamReader(gz, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    text = reader.ReadToEnd();
                }
                else
                {
                    using var reader = new StreamReader(raw, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    text = reader.ReadToEnd();
                }
            }

            if (string.IsNullOrEmpty(text))
                continue;

            var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            ScanLines(effectiveRel, lines, violations, ref ignoredExemptions, displayPath: rel);
        }

        return violations;
    }

    private static void WriteZipTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private static void WriteZipGzipEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName);
        using var stream = entry.Open();
        using var gz = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        using var writer = new StreamWriter(gz, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
