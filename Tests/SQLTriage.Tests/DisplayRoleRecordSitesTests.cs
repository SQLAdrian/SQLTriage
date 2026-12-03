/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// R14/R16 (lane bundle-u8-lan-sign-in, C3-07): no product source writes the RAW store role into a label or a record.
    /// A record names WHO through <c>UserState.AuditActor</c> and a ROLE through <c>UserState.DisplayRole</c>.
    ///
    /// <para><b>TRIPWIRE: it scans characters, not a parse.</b> It enumerates EVERY <c>*.cs</c> and <c>*.razor</c> under
    /// the repo root (<see cref="ProductSourceFiles"/>), leaving out only Tests/, bin/, obj/, node_modules/ and folders
    /// whose name starts with a dot. It drops <c>@* ... *@</c>, <c>/* ... */</c> and <c>//</c> comment text, matches
    /// <c>[Uu]serState\??\.Role\b</c>, and asserts zero sites remain (including Pages/QuickCheck.razor).</para>
    ///
    /// <para><b>WIDENED 2026-12-01 (lane antigravity-waves-1-7-land, K17 member W1-09, gate finding MUT-02).</b> Until then
    /// it read only <c>*.razor</c> and <c>*.razor.cs</c> under Pages/ and Components/, and matched only a receiver spelled
    /// <c>UserState</c>. A service, a CLI command or a root file that wrote the raw role was not seen, and neither was a
    /// field named <c>_userState</c>. The two fact names still say "page or component" because the lane's mutants name
    /// them; both now read every product source file.</para>
    ///
    /// <para><b>WHAT IT CANNOT SEE.</b> A reader that holds the state under a name that does not end in
    /// <c>UserState</c> or <c>userState</c> (<c>state.Role</c>); a read through reflection; and a site that follows a
    /// string literal holding <c>/*</c>, because the comment strip then removes code up to the next <c>*/</c>. It also
    /// reads the files on disk, so a product source file in a folder named like one of the skipped ones is not read.</para>
    /// </summary>
    public sealed class DisplayRoleRecordSitesTests
    {
        private static readonly Dictionary<string, int> Exempt = new(StringComparer.Ordinal);

        private static readonly Regex RawRoleRead = new(@"[Uu]serState\??\.Role\b");

        /// <summary>Folder names the walk does not enter: the tests, build output and package folders.</summary>
        private static readonly HashSet<string> SkippedFolders =
            new(StringComparer.OrdinalIgnoreCase) { "Tests", "bin", "obj", "node_modules" };

        private static string StripComments(string source)
        {
            var s = Regex.Replace(source, @"@\*.*?\*@", "", RegexOptions.Singleline);
            s = Regex.Replace(s, @"/\*.*?\*/", "", RegexOptions.Singleline);
            s = Regex.Replace(s, @"//.*$", "", RegexOptions.Multiline);
            return s;
        }

        /// <summary>
        /// THE ONE ENUMERATOR both facts read: every <c>*.cs</c> and <c>*.razor</c> under <paramref name="root"/>,
        /// outside <see cref="SkippedFolders"/> and dot-folders. A directory walk, so a new product folder is read
        /// without an edit here.
        /// </summary>
        private static IEnumerable<string> ProductSourceFiles(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith(".", StringComparison.Ordinal) || SkippedFolders.Contains(name)) continue;
                    pending.Push(sub);
                }

                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                        || file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                        yield return file;
                }
            }
        }

        private static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

        /// <summary>Raw role reads per file (root-relative, forward slashes), and every file the scan read.</summary>
        private static Dictionary<string, int> RawRoleReads(string root, out List<string> scanned)
        {
            var hits = new Dictionary<string, int>(StringComparer.Ordinal);
            scanned = new List<string>();
            foreach (var file in ProductSourceFiles(root))
            {
                var rel = Relative(root, file);
                scanned.Add(rel);
                var count = RawRoleRead.Matches(StripComments(File.ReadAllText(file))).Count;
                if (count > 0) hits[rel] = count;
            }
            return hits;
        }

        [Fact]
        public void No_page_or_component_reads_the_raw_store_role()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var hits = RawRoleReads(root, out var scanned);

            Assert.True(scanned.Count > 300, "the scan found only " + scanned.Count + " files; the enumerator is broken");
            foreach (var folder in new[] { "Pages/", "Components/", "Data/" })
                Assert.True(scanned.Any(f => f.StartsWith(folder, StringComparison.Ordinal)),
                    "the scan read no file under " + folder + "; the enumerator is broken");
            Assert.True(!scanned.Any(f => f.StartsWith("Tests/", StringComparison.OrdinalIgnoreCase)),
                "the scan read a file under Tests/; test fixtures are not product sites");

            var unexpected = hits.Where(h => !Exempt.TryGetValue(h.Key, out var n) || n != h.Value)
                .Select(h => h.Key + " x" + h.Value).ToList();
            var stale = Exempt.Where(e => !hits.ContainsKey(e.Key)).Select(e => e.Key).ToList();
            Assert.True(unexpected.Count == 0,
                "Raw UserState.Role read in: " + string.Join(", ", unexpected)
                + ". A record names WHO through UserState.AuditActor and a ROLE through UserState.DisplayRole.");
            Assert.True(stale.Count == 0, "Exempt entries no longer found (remove them): " + string.Join(", ", stale));
        }

        [Fact]
        public void No_page_or_component_combines_EnvironmentUserName_and_UserState()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var hits = new List<string>();
            foreach (var file in ProductSourceFiles(root))
            {
                var stripped = StripComments(File.ReadAllText(file));
                if (Regex.IsMatch(stripped, @"Environment\.UserName.*UserState"))
                    hits.Add(Relative(root, file));
            }

            Assert.True(hits.Count == 0,
                "Environment.UserName combined with UserState in: " + string.Join(", ", hits)
                + ". Use UserState.AuditActor and UserState.DisplayRole.");
        }

        /// <summary>
        /// The instrument's own control (W1-09): on a tree it makes under the temp folder, the scan reports a raw role
        /// read in a service and in a root file, whatever the receiver's first letter, and reports nothing for comment
        /// text, a longer member name, the tests folder or build output. Without this a broken walk reads as a clean tree.
        /// </summary>
        [Fact]
        public void The_scan_sees_a_raw_role_read_in_any_product_folder_and_skips_tests_and_comments()
        {
            var root = Path.Combine(Path.GetTempPath(), "sqlt-display-role-scan-" + Guid.NewGuid().ToString("N"));
            try
            {
                WriteFixture(root, "Data/Services/Writer.cs",
                    "class Writer { string Who(AppUserState _userState) => _userState.Role; }");
                WriteFixture(root, "Program.cs", "var who = UserState?.Role;");
                WriteFixture(root, "Pages/Page.razor", "@* UserState.Role *@\n<p>@UserState.DisplayRole</p>");
                WriteFixture(root, "Data/Commented.cs", "// UserState.Role\n/* userState.Role */\nclass C { }");
                WriteFixture(root, "Data/LongerName.cs", "class R { string X(AppUserState UserState) => UserState.RoleName; }");
                WriteFixture(root, "Tests/SQLTriage.Tests/Fixture.cs",
                    "class F { string Who(AppUserState userState) => userState.Role; }");
                WriteFixture(root, "obj/Generated.cs", "class G { string Who(AppUserState userState) => userState.Role; }");
                WriteFixture(root, ".hidden/Hidden.cs", "class H { string Who(AppUserState userState) => userState.Role; }");

                var hits = RawRoleReads(root, out var scanned);

                Assert.Equal(
                    new[] { "Data/Services/Writer.cs x1", "Program.cs x1" },
                    hits.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => h.Key + " x" + h.Value).ToArray());
                Assert.Equal(
                    new[] { "Data/Commented.cs", "Data/LongerName.cs", "Data/Services/Writer.cs", "Pages/Page.razor", "Program.cs" },
                    scanned.OrderBy(f => f, StringComparer.Ordinal).ToArray());
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }

        private static void WriteFixture(string root, string relativePath, string text)
        {
            var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
    }
}
