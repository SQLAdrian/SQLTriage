/* In the name of God, the Merciful, the Compassionate */

// Lane sbom-in-release-kit (2026-10-19). Exercises THE ONE SBOM checker, build/sbom/Test-SbomClean.ps1.
//
// INVARIANT I2: the SBOM a client kit ships names no build-box path and no user or machine name. The SAME script
// runs in SQLTriage.csproj's GenerateReleaseSbom target on every Release publish (it fails the publish on exit 1),
// so these tests exercise the rule the publish enforces, never a copy of it. Each leak rule has a planted value
// that must go red; a clean CycloneDX 1.6 file (with https URLs and purls, which contain "s:/" and "g:n") must
// stay green. The checker also refuses a file that is not CycloneDX 1.6, that carries no release version, that
// lists Microsoft.AspNetCore.App.Internal.Assets, DartSassBuilder, or SkiaSharp.NativeAssets.macOS (packages that do not ship on win-x64), or that lacks a
// component the profile ships (-RequireComponent BlazorHybridBridge on the full profiles).
// The checker is a CHARACTER scan of decoded JSON strings: a path split across two strings is not seen.
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class SbomCleanCheckerTests
{
    private readonly ITestOutputHelper _out;
    public SbomCleanCheckerTests(ITestOutputHelper output) => _out = output;

    private static JsonObject CleanBom() => JsonNode.Parse("""
        {
          "bomFormat": "CycloneDX",
          "specVersion": "1.6",
          "serialNumber": "urn:uuid:3e671687-395b-41f5-a30f-a58921a69b79",
          "version": 1,
          "metadata": {
            "lifecycles": [ { "phase": "build" } ],
            "manufacturer": { "name": "Adrian Sullivan" },
            "component": { "type": "application", "bom-ref": "SQLTriage@0.99.4.4700", "name": "SQLTriage", "version": "0.99.4.4700" }
          },
          "components": [
            {
              "type": "library", "bom-ref": "pkg:nuget/Newtonsoft.Json@13.0.3", "name": "Newtonsoft.Json", "version": "13.0.3",
              "purl": "pkg:nuget/Newtonsoft.Json@13.0.3",
              "licenses": [ { "license": { "id": "MIT" } } ],
              "externalReferences": [ { "type": "website", "url": "https://www.newtonsoft.com/json" },
                                      { "type": "vcs", "url": "https://github.com/home/Users/example" } ]
            },
            { "type": "library", "bom-ref": "BlazorHybridBridge@1.0.0", "name": "BlazorHybridBridge", "version": "1.0.0" }
          ]
        }
        """)!.AsObject();

    private (int ExitCode, string Output) Check(JsonNode bom, params string[] args) => CheckText(bom.ToJsonString(), args);

    private (int ExitCode, string Output) CheckText(string text, params string[] args)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sqlt-sbom-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var file = Path.Combine(dir, "sbom.cdx.json");
            File.WriteAllText(file, text, new UTF8Encoding(false));
            var script = Path.Combine(FrkContractTests.RepoRoot(), "build", "sbom", "Test-SbomClean.ps1");
            Assert.True(File.Exists(script), "the checker is missing: " + script);
            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add("-Path");
            psi.ArgumentList.Add(file);
            foreach (var a in args) psi.ArgumentList.Add(a);
            var run = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(120), "the checker");
            var output = run.Output;
            _out.WriteLine("exit=" + run.ExitCode + " " + string.Join(" ", args));
            _out.WriteLine(output);
            return (run.ExitCode, output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void A_clean_CycloneDX_16_sbom_passes()
    {
        var (exit, output) = Check(CleanBom(), "-ExpectVersion", "0.99.4.4700", "-RequireComponent", "BlazorHybridBridge");
        Assert.Equal(0, exit);
        Assert.Contains("SBOM CHECK PASSED", output);
    }

    [Theory]
    [InlineData("drive", @"C:\GitHub\SQLTriage-dev\SQLTriage.csproj")]
    [InlineData("drive", "d:/agent/_work/1/s/SQLTriage.csproj")]
    [InlineData("drive", @"file:///C:/build/obj/project.assets.json")]
    [InlineData("drive", "file:///C%3A%5CUsers%5Csomeone%5Csrc%5Cx.csproj")]
    [InlineData("unc", @"\\buildbox\drop\SQLTriage")]
    [InlineData("unc", "//buildserver/drop/SQLTriage/obj/project.assets.json")]
    [InlineData("unc", @"\\?\UNC\buildserver\drop\x")]
    [InlineData("unc", @"\\buildserver")]
    [InlineData("unixhome", "/home/runner/work/SQLTriage/SQLTriage.csproj")]
    [InlineData("unixhome", "/Users/someone/src/SQLTriage.csproj")]
    [InlineData("drive", @"PathC:\build\x.dll")]
    [InlineData("unixhome", "/tmp/build/x.dll")]
    [InlineData("unixhome", "https://example.com/a see /home/runner/x")]
    [InlineData("unixhome", "(https://github.com/a/b)/home/z")]
    [InlineData("unixhome", "https://example.com/a,/home/y")]
    [InlineData("fileuri", "file://buildserver/share/x")]
    public void A_planted_path_leak_fails(string rule, string leak)
    {
        var bom = CleanBom();
        bom["components"]![0]!["description"] = "built from " + leak;
        var (exit, output) = Check(bom);
        Assert.Equal(1, exit);
        Assert.Contains("[" + rule + "]", output);
    }

    [Theory]
    [InlineData("https://github.com/x/home/y")]
    [InlineData("pkg:nuget/Foo@1.0")]
    [InlineData("https://example.com/tmp/x")]
    public void A_url_or_purl_that_holds_a_path_word_passes(string value)
    {
        var bom = CleanBom();
        bom["components"]![0]!["description"] = "built from " + value;
        var (exit, output) = Check(bom);
        Assert.Equal(0, exit);
        Assert.Contains("SBOM CHECK PASSED", output);
    }

    [Fact]
    public void The_current_user_name_fails()
    {
        var bom = CleanBom();
        bom["metadata"]!["component"]!["description"] = "packed by " + Environment.UserName + " tonight";
        var (exit, output) = Check(bom);
        Assert.Equal(1, exit);
        Assert.Contains("[user]", output);
    }

    [Fact]
    public void The_machine_name_fails()
    {
        var bom = CleanBom();
        bom["components"]![1]!["bom-ref"] = Environment.MachineName + "-BlazorHybridBridge@1.0.0";
        var (exit, output) = Check(bom);
        Assert.Equal(1, exit);
        Assert.Contains("[machine]", output);
    }

    [Theory]
    [InlineData("Microsoft.AspNetCore.App.Internal.Assets")]
    [InlineData("DartSassBuilder")]
    [InlineData("SkiaSharp.NativeAssets.macOS")]
    public void A_build_time_package_that_does_not_ship_fails(string packageName)
    {
        var bom = CleanBom();
        bom["components"]!.AsArray().Add(JsonNode.Parse(
            $$"""{ "type": "library", "name": "{{packageName}}", "version": "1.0.0" }"""));
        var (exit, output) = Check(bom);
        Assert.Equal(1, exit);
        Assert.Contains("[not-shipped]", output);
        Assert.Contains(packageName, output);
    }

    [Fact]
    public void A_missing_required_component_fails()
    {
        var bom = CleanBom();
        bom["components"]!.AsArray().RemoveAt(1);
        var (exit, output) = Check(bom, "-RequireComponent", "BlazorHybridBridge");
        Assert.Equal(1, exit);
        Assert.Contains("[missing]", output);
    }

    [Theory]
    [InlineData("specVersion", "1.7")]
    [InlineData("bomFormat", "SPDX")]
    public void A_file_that_is_not_CycloneDX_16_fails(string field, string value)
    {
        var bom = CleanBom();
        bom[field] = value;
        var (exit, output) = Check(bom);
        Assert.Equal(1, exit);
        Assert.Contains("[format]", output);
    }

    [Fact]
    public void The_tool_default_version_or_a_wrong_version_fails()
    {
        var bom = CleanBom();
        bom["metadata"]!["component"]!["version"] = "0.0.0";
        Assert.Equal(1, Check(bom).ExitCode);
        var (exit, output) = Check(CleanBom(), "-ExpectVersion", "0.99.4.4701");
        Assert.Equal(1, exit);
        Assert.Contains("[format]", output);
    }

    [Fact]
    public void A_file_that_is_not_json_fails()
    {
        var (exit, output) = CheckText("{ this is not json");
        Assert.Equal(1, exit);
        Assert.Contains("[json]", output);
    }
}
