/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Regression tests for member m3 (INV-3): <see cref="AuditLogService.ReadEntries"/> normalises
    /// <c>from</c> and <c>to</c> to UTC regardless of <see cref="DateTimeKind"/> so Local and Unspecified
    /// caller bounds match the UTC audit segment file names and UTC entry timestamps.
    ///
    /// <para>Note: On a UTC host where <see cref="TimeZoneInfo.Local"/> has zero offset, Local equals UTC;
    /// on non-UTC hosts (such as NZDT UTC+13), the local-day-boundary test fails on the unfixed base
    /// and proves the conversion.</para>
    /// </summary>
    public sealed class AuditLogReadEntriesUtcTests : IDisposable
    {
        private readonly string _tempDir;

        public AuditLogReadEntriesUtcTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "audit-utc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup */ }
        }

        [Fact]
        public void ReadEntries_ReturnsSameWrittenEntry_ForUtcLocalAndUnspecifiedBounds()
        {
            using var svc = new AuditLogService(_tempDir, startFlushTimer: false);
            svc.LogUserAdded("test-actor", "utc.user@example.com", "viewer");
            svc.Flush();

            var anchorUtc = DateTime.UtcNow;
            var fromUtc = anchorUtc.AddMinutes(-2);
            var toUtc = anchorUtc.AddMinutes(2);

            var fromLocal = fromUtc.ToLocalTime();
            var toLocal = toUtc.ToLocalTime();

            var fromUnspecified = DateTime.SpecifyKind(fromLocal, DateTimeKind.Unspecified);
            var toUnspecified = DateTime.SpecifyKind(toLocal, DateTimeKind.Unspecified);

            var utcRead = svc.ReadEntries(fromUtc, toUtc);
            var localRead = svc.ReadEntries(fromLocal, toLocal);
            var unspecRead = svc.ReadEntries(fromUnspecified, toUnspecified);

            Assert.True(utcRead.Complete);
            Assert.Single(utcRead.Entries);
            Assert.Equal("utc.user@example.com", utcRead.Entries[0].Details["AddedUser"]);
            Assert.Equal(utcRead.Entries.Count, localRead.Entries.Count);
            Assert.Equal(utcRead.Entries.Count, unspecRead.Entries.Count);
            Assert.Equal(utcRead.Entries[0].Timestamp.Ticks, localRead.Entries[0].Timestamp.Ticks);
            Assert.Equal(utcRead.Entries[0].Timestamp.Ticks, unspecRead.Entries[0].Timestamp.Ticks);

            // Empty range when from > to stays empty regardless of kind.
            Assert.Empty(svc.ReadEntries(toLocal, fromLocal).Entries);
        }

        [Fact]
        public void ReadEntries_FindsEntryWrittenInPriorUtcDay_WhenQueryUsesLocalMidnightWindow()
        {
            var localMid = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Local);
            var localEnd = new DateTime(2026, 11, 30, 23, 59, 59, DateTimeKind.Local);
            var offset = TimeZoneInfo.Local.GetUtcOffset(localMid);

            // Pick an instant 90 minutes into local 2026-11-30; on UTC+13 this falls on UTC 2026-11-29 12:30Z.
            var entryLocal = localMid.AddMinutes(90);
            var entryUtc = TimeZoneInfo.ConvertTimeToUtc(entryLocal);
            var utcFile = Path.Combine(_tempDir, $"audit-{entryUtc:yyyy-MM-dd}.jsonl");

            using var svc = new AuditLogService(_tempDir, startFlushTimer: false);
            var entry = new AuditLogEntry
            {
                Timestamp = entryUtc,
                EventType = AuditEventType.UserAdded,
                Severity = AuditSeverity.Info,
                Message = "local-midnight boundary check",
            };
            File.WriteAllText(utcFile, JsonSerializer.Serialize(entry) + "\n", Encoding.UTF8);

            var expectedUtcRead = svc.ReadEntries(TimeZoneInfo.ConvertTimeToUtc(localMid), TimeZoneInfo.ConvertTimeToUtc(localEnd));
            var actualLocalRead = svc.ReadEntries(localMid, localEnd);
            var unspecMid = DateTime.SpecifyKind(localMid, DateTimeKind.Unspecified);
            var unspecEnd = DateTime.SpecifyKind(localEnd, DateTimeKind.Unspecified);
            var actualUnspecRead = svc.ReadEntries(unspecMid, unspecEnd);

            Assert.Single(expectedUtcRead.Entries);
            Assert.Single(actualLocalRead.Entries);
            Assert.Single(actualUnspecRead.Entries);
            Assert.Equal(entryUtc.Ticks, actualLocalRead.Entries[0].Timestamp.Ticks);
            Assert.Equal(entryUtc.Ticks, actualUnspecRead.Entries[0].Timestamp.Ticks);

            // Confirm the boundary really crossed UTC day on non-zero positive offsets like NZDT (+13:00).
            if (offset >= TimeSpan.FromHours(2))
            {
                Assert.NotEqual(localMid.Date, entryUtc.Date);
            }

            // Deleting the folder after construction forces DirectoryNotFoundException (IOException) in ReadEntries: fail-closed.
            var missingDir = Path.Combine(_tempDir, "missing-folder");
            using var missingSvc = new AuditLogService(missingDir, startFlushTimer: false);
            Directory.Delete(missingDir, recursive: true);
            var missingRead = missingSvc.ReadEntries(localMid, localEnd);
            Assert.False(missingRead.Complete);
        }
    }
}
