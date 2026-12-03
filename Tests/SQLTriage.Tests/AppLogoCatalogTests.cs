/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The app logo catalogue (lane alt-logo-swap): the one list every surface reads (I1), its
    /// fallback (I3), and the files each mark ships. The .ico checks read the REAL files under the
    /// repo's wwwroot, and decode each through BOTH decoders MainWindow uses (System.Drawing.Icon for
    /// the tray, WPF BitmapFrame for the window), so a file one of them cannot read goes red here
    /// rather than as a blank tray icon on a client's box.
    /// </summary>
    public class AppLogoCatalogTests
    {
        private static string RepoWebRoot() => Path.Combine(FrkContractTests.RepoRoot(), "wwwroot");

        private static IEnumerable<AppLogoEntry> NonStandard() => AppLogoCatalog.All.Where(e => !e.IsStandard);

        [Fact]
        public void Ids_are_unique_and_exactly_one_is_standard_with_no_ico()
        {
            var ids = AppLogoCatalog.All.Select(e => e.Id).ToList();
            Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(5, ids.Count);

            var standard = Assert.Single(AppLogoCatalog.All, e => e.IsStandard);
            Assert.Equal(AppLogoCatalog.StandardId, standard.Id);
            Assert.Null(standard.IconPath);
            Assert.Same(standard, AppLogoCatalog.Standard);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("bogus")]
        public void Resolve_returns_standard_for_null_empty_or_unknown(string? id)
        {
            Assert.Equal(AppLogoCatalog.StandardId, AppLogoCatalog.Resolve(id).Id);
            Assert.Equal(AppLogoCatalog.StandardId, AppLogoCatalog.Normalise(id));
        }

        [Fact]
        public void Resolve_finds_each_mark_by_id()
        {
            foreach (var e in AppLogoCatalog.All)
                Assert.Same(e, AppLogoCatalog.Resolve(e.Id));
            Assert.Equal("d20", AppLogoCatalog.Resolve("D20").Id);
        }

        [Fact]
        public void Every_non_standard_mark_has_its_three_files_under_the_repo_wwwroot()
        {
            var webRoot = RepoWebRoot();
            var missing = NonStandard()
                .SelectMany(AppLogoCatalog.WebRelativeFiles)
                .Select(r => AppLogoCatalog.PhysicalPath(webRoot, r))
                .Where(p => !File.Exists(p))
                .ToList();
            Assert.True(NonStandard().Count() == 4, "expected four non-standard marks");
            Assert.True(missing.Count == 0, "missing logo files:\n  " + string.Join("\n  ", missing));
            Assert.All(NonStandard(), e => Assert.Equal(3, AppLogoCatalog.WebRelativeFiles(e).Count));
        }

        [Fact]
        public void A_missing_file_or_unknown_id_shows_standard_and_a_complete_mark_shows_itself()
        {
            var empty = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), "applogo-empty-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                Assert.True(AppLogoCatalog.ResolveUsable("d20", empty).IsStandard);
                Assert.True(AppLogoCatalog.ResolveUsable("bogus", RepoWebRoot()).IsStandard);
                Assert.Equal("d20", AppLogoCatalog.ResolveUsable("d20", RepoWebRoot()).Id);
                Assert.False(AppLogoCatalog.IsAvailable(AppLogoCatalog.Resolve("d20"), empty));
                Assert.True(AppLogoCatalog.IsAvailable(AppLogoCatalog.Standard, empty));
            }
            finally
            {
                Directory.Delete(empty, true);
            }
        }

        [Fact]
        public void Every_window_ico_parses_and_holds_a_16px_and_a_256px_frame()
        {
            foreach (var e in NonStandard())
            {
                var path = AppLogoCatalog.IconFullPath(e, RepoWebRoot())!;
                var sizes = IcoFrameSizes(path);
                Assert.True(sizes.Contains(16) && sizes.Contains(256),
                    Path.GetFileName(path) + " frames: " + string.Join(",", sizes));
            }
        }

        [Fact]
        public void Every_favicon_parses_and_holds_a_16px_frame()
        {
            var webRoot = RepoWebRoot();
            var favicons = AppLogoCatalog.All.Select(e => AppLogoCatalog.PhysicalPath(webRoot, e.FaviconPath)).ToList();
            Assert.Contains(favicons, p => p.EndsWith(Path.Combine("wwwroot", "favicon.ico"), StringComparison.OrdinalIgnoreCase));
            foreach (var path in favicons)
            {
                var sizes = IcoFrameSizes(path);
                Assert.True(sizes.Contains(16), Path.GetFileName(path) + " frames: " + string.Join(",", sizes));
            }
        }

        [Fact]
        public void Every_window_ico_decodes_through_System_Drawing_and_WPF_BitmapFrame()
        {
            var paths = NonStandard().Select(e => AppLogoCatalog.IconFullPath(e, RepoWebRoot())!).ToList();
            Assert.Equal(4, paths.Count);

            // The tray decoder, at the sizes a tray icon is drawn (16 px at 100%, 32 px at 200%).
            // Not 256: MEASURED 2026-09-22, System.Drawing.Icon asked for 256 returns the 128 frame
            // (the header check above proves the 256 frame is present). The tray never asks for it.
            foreach (var path in paths)
            {
                using var small = new System.Drawing.Icon(path, 16, 16);
                Assert.Equal(16, small.Width);
                using var large = new System.Drawing.Icon(path, 32, 32);
                Assert.Equal(32, large.Width);
                using var bitmap = small.ToBitmap();
                Assert.Equal(16, bitmap.Width);
            }

            // The window decoder. WPF imaging needs an STA thread.
            Exception? failure = null;
            var frames = new List<string>();
            var sta = new Thread(() =>
            {
                try
                {
                    foreach (var path in paths)
                    {
                        var frame = System.Windows.Media.Imaging.BitmapFrame.Create(
                            new Uri(path, UriKind.Absolute),
                            System.Windows.Media.Imaging.BitmapCreateOptions.None,
                            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                        Assert.True(frame.PixelWidth > 0, path);
                        Assert.NotNull(frame.Decoder);
                        frames.Add(Path.GetFileName(path) + ":" + frame.Decoder.Frames.Count);
                    }
                }
                catch (Exception ex) { failure = ex; }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            Assert.True(sta.Join(TimeSpan.FromSeconds(60)), "the STA decode thread did not finish");
            Assert.Null(failure);
            Assert.Equal(4, frames.Count);
        }

        /// <summary>Reads the ICONDIR header: every frame's width (0 in the byte means 256).</summary>
        private static List<int> IcoFrameSizes(string path)
        {
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length >= 6, path + " is too short to be an .ico");
            Assert.True(BitConverter.ToUInt16(bytes, 0) == 0 && BitConverter.ToUInt16(bytes, 2) == 1,
                path + " has no ICO header");
            int count = BitConverter.ToUInt16(bytes, 4);
            Assert.True(count > 0 && bytes.Length >= 6 + 16 * count, path + " has a bad frame count " + count);
            var sizes = new List<int>();
            for (var i = 0; i < count; i++)
            {
                var entry = 6 + 16 * i;
                int w = bytes[entry] == 0 ? 256 : bytes[entry];
                int h = bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
                var size = BitConverter.ToInt32(bytes, entry + 8);
                var offset = BitConverter.ToInt32(bytes, entry + 12);
                Assert.True(w == h && size > 0 && offset > 0 && (long)offset + size <= bytes.Length,
                    path + " frame " + i + " is malformed");
                sizes.Add(w);
            }
            return sizes;
        }
    }
}
