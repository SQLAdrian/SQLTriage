/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (lane bundle-community-public-download, 2026-12-02): <b>every community-profile restore is LOCKED,
    /// whatever its caller, against a committed community lock.</b>
    ///
    /// <para>Community conditions out the ModelContextProtocol package and the BlazorHybridBridge ProjectReference, so
    /// its graph is not the one in <c>packages.lock.json</c>: a locked community restore against that file failed
    /// NU1004, and every caller restored community unlocked. ONE shared thing fixes the class: in BOTH
    /// <c>SQLTriage.csproj</c> and <c>Tests/SQLTriage.Tests/SQLTriage.Tests.csproj</c>, a <c>NuGetLockFilePath</c>
    /// of <c>packages.community.lock.json</c> and a <c>RestoreLockedMode</c> of true, each conditioned on the
    /// community profile (the latter also on <c>SQLTriageRegenerateLock</c> not being true, the one way to
    /// regenerate).</para>
    ///
    /// <para>NuGet checks only a lock that EXISTS: with the community lock absent, a locked restore returned 0 and
    /// wrote a fresh one (gate-small G1). So both projects also carry the target <c>SQLTriageCommunityLockMustExist</c>,
    /// run before NuGet builds the project's restore graph: it refuses an absent lock, and refuses
    /// <c>SQLTriageRegenerateLock=true</c> when it comes from the environment (gate-small G5). And no lock file ships:
    /// <c>SQLTriage.csproj</c>'s <c>DefaultItemExcludes</c> names <c>packages.*.lock.json</c> (gate-small G2; the
    /// SDK excludes only <c>packages.lock.json</c>).</para>
    ///
    /// <para>STRUCTURAL: the csproj files are read as XML trees and the lock files as JSON. The full lock is also
    /// required to carry ModelContextProtocol, so a swapped pair of lock files is red.</para>
    /// </summary>
    public sealed class CommunityLockFileCensusTests
    {
        private const string CommunityLock = "packages.community.lock.json";
        private const string LockCondition = "'$(SQLTriageProfile)'=='community'";
        private const string LockedModeCondition = "'$(SQLTriageProfile)'=='community'AND'$(SQLTriageRegenerateLock)'!='true'";

        private const string GuardTarget = "SQLTriageCommunityLockMustExist";
        private const string AbsentLockErrorCondition =
            "'$(SQLTriageRegenerateLock)'!='true'AND!Exists('$(MSBuildProjectDirectory)\\packages.community.lock.json')";
        private const string EnvironmentErrorCondition =
            "'$(SQLTriageRegenerateLock)'=='true'AND'$([System.Environment]::GetEnvironmentVariable(`SQLTriageRegenerateLock`))'!=''";
        private const string LockExclude = "**\\packages.*.lock.json";

        private static string Root() => RawPassedScan.RepoRoot().FullName;

        public static IEnumerable<object[]> Projects() => new[]
        {
            new object[] { "SQLTriage.csproj" },
            new object[] { "Tests/SQLTriage.Tests/SQLTriage.Tests.csproj" },
        };

        private static string Normalise(string? condition) =>
            Regex.Replace(condition ?? string.Empty, @"\s+", string.Empty);

        /// <summary>The condition an element is evaluated under: its own, and its PropertyGroup's.</summary>
        private static List<string> Conditions(XElement e) =>
            new[] { (string?)e.Attribute("Condition"), (string?)e.Parent?.Attribute("Condition") }
                .Where(c => !string.IsNullOrWhiteSpace(c)).Select(Normalise).ToList();

        private static string At(XElement e) => $"line {((System.Xml.IXmlLineInfo)e).LineNumber}";

        [Theory]
        [MemberData(nameof(Projects))]
        public void Each_project_reads_the_community_lock_in_locked_mode_under_the_community_profile(string rel)
        {
            var path = Path.Combine(Root(), rel.Replace('/', Path.DirectorySeparatorChar));
            var doc = XDocument.Load(path, LoadOptions.SetLineInfo);

            var lockPaths = doc.Descendants().Where(e => e.Name.LocalName == "NuGetLockFilePath").ToList();
            Assert.True(lockPaths.Count == 1,
                $"{rel} must set NuGetLockFilePath exactly once (found {lockPaths.Count}); without it a community restore reads the FULL lock and fails NU1004, or floats");
            var lp = lockPaths[0];
            Assert.True(lp.Value.Trim() == CommunityLock, $"{rel} {At(lp)}: NuGetLockFilePath is '{lp.Value.Trim()}', expected {CommunityLock}");
            Assert.True(Conditions(lp).SequenceEqual(new[] { LockCondition }, StringComparer.OrdinalIgnoreCase),
                $"{rel} {At(lp)}: NuGetLockFilePath must be conditioned on exactly {LockCondition} (found: {string.Join(" | ", Conditions(lp))})");

            var locked = doc.Descendants().Where(e => e.Name.LocalName == "RestoreLockedMode").ToList();
            Assert.True(locked.Count == 1,
                $"{rel} must set RestoreLockedMode exactly once (found {locked.Count}): the community restore is locked by the PROJECT, so no caller can forget it");
            var lm = locked[0];
            Assert.True(string.Equals(lm.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase), $"{rel} {At(lm)}: RestoreLockedMode is '{lm.Value.Trim()}', expected true");
            Assert.True(Conditions(lm).SequenceEqual(new[] { LockedModeCondition }, StringComparer.OrdinalIgnoreCase),
                $"{rel} {At(lm)}: RestoreLockedMode must be conditioned on exactly {LockedModeCondition} (found: {string.Join(" | ", Conditions(lm))})");

            var pg = lm.Parent!;
            Assert.True(lp.Parent == pg && pg.Elements().Any(e => e.Name.LocalName == "RestorePackagesWithLockFile" && e.Value.Trim() == "true"),
                $"{rel}: NuGetLockFilePath and RestoreLockedMode must sit beside RestorePackagesWithLockFile=true in one PropertyGroup");
        }

        [Theory]
        [MemberData(nameof(Projects))]
        public void Each_project_refuses_an_absent_community_lock_and_an_environment_regenerate_before_the_restore_graph(string rel)
        {
            var path = Path.Combine(Root(), rel.Replace('/', Path.DirectorySeparatorChar));
            var doc = XDocument.Load(path, LoadOptions.SetLineInfo);
            var targets = doc.Root!.Elements().Where(e => e.Name.LocalName == "Target"
                && (string?)e.Attribute("Name") == GuardTarget).ToList();
            Assert.True(targets.Count == 1,
                $"{rel} must declare the target {GuardTarget} exactly once (found {targets.Count}): without it a community restore with the lock ABSENT returns 0 and writes a fresh lock");
            var t = targets[0];
            Assert.True(Normalise((string?)t.Attribute("Condition")).Equals(LockCondition, StringComparison.OrdinalIgnoreCase),
                $"{rel} {At(t)}: {GuardTarget} must be conditioned on exactly {LockCondition}");

            // The hook: _GenerateProjectRestoreGraph runs once per project in the restore closure (also when this project
            // is a ProjectReference of the one restored), _GenerateRestoreGraphProjectEntry for the entry project; both
            // run before the restore task writes any lock file.
            var before = ((string?)t.Attribute("BeforeTargets") ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var hook in new[] { "_GenerateProjectRestoreGraph", "_GenerateRestoreGraphProjectEntry" })
                Assert.True(before.Contains(hook, StringComparer.OrdinalIgnoreCase),
                    $"{rel} {At(t)}: {GuardTarget} must run BeforeTargets {hook} (found '{string.Join(";", before)}'); a target that fires after the restore has written a lock is too late");

            var errors = t.Elements().Where(e => e.Name.LocalName == "Error").ToList();
            Assert.True(errors.Any(e => Normalise((string?)e.Attribute("Condition")) == AbsentLockErrorCondition),
                $"{rel} {At(t)}: {GuardTarget} must hold an Error conditioned on exactly {AbsentLockErrorCondition} (the lock is ABSENT and this is not a regenerate)");
            Assert.True(errors.Any(e => Normalise((string?)e.Attribute("Condition")) == EnvironmentErrorCondition),
                $"{rel} {At(t)}: {GuardTarget} must hold an Error conditioned on exactly {EnvironmentErrorCondition} (the regenerate switch came from the ENVIRONMENT)");
        }

        [Fact]
        public void The_app_project_keeps_every_packages_lock_variant_out_of_its_content()
        {
            var path = Path.Combine(Root(), "SQLTriage.csproj");
            var doc = XDocument.Load(path, LoadOptions.SetLineInfo);
            var lp = doc.Descendants().Single(e => e.Name.LocalName == "NuGetLockFilePath");
            // The lock PropertyGroup also holds the project's first DefaultItemExcludes (tools, Tests, publish and more):
            // the census reads the ONE element in that group that names the lock exclude.
            var excludes = lp.Parent!.Elements().Where(e => e.Name.LocalName == "DefaultItemExcludes"
                && e.Value.Split(';').Any(x => string.Equals(x.Trim(), LockExclude, StringComparison.OrdinalIgnoreCase))).ToList();
            Assert.True(excludes.Count == 1,
                $"SQLTriage.csproj: the lock PropertyGroup must name {LockExclude} in exactly one DefaultItemExcludes (found {excludes.Count}); the SDK's **\\*.json Content glob otherwise ships packages.community.lock.json in every publish");
            var parts = excludes[0].Value.Split(';').Select(x => x.Trim()).ToList();
            Assert.True(parts.Count > 1 && parts[0] == "$(DefaultItemExcludes)",
                $"SQLTriage.csproj {At(excludes[0])}: DefaultItemExcludes must APPEND to $(DefaultItemExcludes), not replace it");
            Assert.True(parts.Contains(LockExclude, StringComparer.OrdinalIgnoreCase),
                $"SQLTriage.csproj {At(excludes[0])}: DefaultItemExcludes must name {LockExclude}");
            Assert.True(Conditions(excludes[0]).Count == 0,
                $"SQLTriage.csproj {At(excludes[0])}: the lock exclude must hold under EVERY profile (no condition)");
        }

        [Theory]
        [MemberData(nameof(Projects))]
        public void Each_community_lock_exists_and_holds_no_internal_only_package_while_the_full_lock_does(string rel)
        {
            var dir = Path.GetDirectoryName(Path.Combine(Root(), rel.Replace('/', Path.DirectorySeparatorChar)))!;
            var community = Path.Combine(dir, CommunityLock);
            var full = Path.Combine(dir, "packages.lock.json");
            Assert.True(File.Exists(community), $"{community} is ABSENT: the community restore of {rel} has no lock to check against");
            Assert.True(File.Exists(full), $"{full} is ABSENT");

            var communityNames = PackageNames(community);
            var fullNames = PackageNames(full);
            Assert.True(communityNames.Count > 0, $"{community} lists no dependency at all: an empty lock proves nothing");

            var leaked = communityNames.Where(IsInternalOnly).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Assert.True(leaked.Count == 0,
                $"{community} carries full-profile-only entries ({string.Join(", ", leaked)}): it was generated without SQLTriageProfile=community, or a csproj condition was lost");
            Assert.True(fullNames.Any(n => n.StartsWith("ModelContextProtocol", StringComparison.OrdinalIgnoreCase)),
                $"{full} carries no ModelContextProtocol entry: the full lock is not the full graph (are the two lock files swapped?)");
        }

        private static bool IsInternalOnly(string name) =>
            name.StartsWith("ModelContextProtocol", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("BlazorHybridBridge", StringComparison.OrdinalIgnoreCase);

        /// <summary>Every package or project name in a lock: each target's entries and each entry's own dependencies.</summary>
        private static List<string> PackageNames(string lockPath)
        {
            var root = JsonNode.Parse(File.ReadAllText(lockPath)) as JsonObject;
            Assert.True(root != null, $"{lockPath} is not a JSON object");
            var targets = root!["dependencies"] as JsonObject;
            Assert.True(targets != null && targets.Count > 0, $"{lockPath} has no 'dependencies' targets");
            var names = new List<string>();
            foreach (var target in targets!)
            {
                if (target.Value is not JsonObject entries) continue;
                foreach (var entry in entries)
                {
                    names.Add(entry.Key);
                    if (entry.Value is JsonObject e && e["dependencies"] is JsonObject deps)
                        names.AddRange(deps.Select(d => d.Key));
                }
            }
            return names;
        }
    }
}
