/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// T10: the three user-mutation entry SHAPES and the hash chain they join. It calls
    /// <c>AuditLogService</c> directly and touches neither Settings nor <c>RbacService</c>, so it
    /// cannot catch a caller that stops writing them. That guard is RbacAuditCompletenessTests,
    /// which drives every RbacService mutator (found from IL) and counts the entries it writes
    /// (lane signin-onboarding-followups; this summary used to claim the guard itself).
    /// </summary>
    public class RbacAuditIntegrationTests : IDisposable
    {
        private readonly string _auditDir;
        private readonly string _rbacDir;

        public RbacAuditIntegrationTests()
        {
            var id = Guid.NewGuid().ToString("N");
            _auditDir = Path.Combine(Path.GetTempPath(), "rbac-audit-int-" + id);
            _rbacDir = Path.Combine(Path.GetTempPath(), "rbac-int-users-" + id);
            Directory.CreateDirectory(_auditDir);
            Directory.CreateDirectory(_rbacDir);
        }

        public void Dispose()
        {
            foreach (var dir in new[] { _auditDir, _rbacDir })
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    }
                    Directory.Delete(dir, recursive: true);
                }
                catch { /* test cleanup; ignore */ }
            }
        }

        // ── T10: 3 RBAC mutation calls produce 3 correctly-typed audit entries ─

        [Fact]
        public void RbacMutations_ProduceAuditChainWithCorrectEventTypes()
        {
            // Arrange: real AuditLogService in test-seam directory
            using var audit = new AuditLogService(_auditDir, startFlushTimer: false);

            const string actor = "test-admin";
            const string targetUser = "jsmith";

            // Act: simulate the three RBAC mutation calls that Settings.razor.cs makes
            audit.LogUserAdded(actor, targetUser, "operator");
            audit.LogUserUpdated(actor, targetUser, "role", oldValue: "operator", newValue: "viewer");
            audit.LogUserRemoved(actor, targetUser, formerRole: "viewer");

            // Flush to disk
            audit.Flush();

            // Assert: exactly 3 entries, event types match sequence
            var all = audit.ReadEntries(
                DateTime.UtcNow.AddMinutes(-5),
                DateTime.UtcNow.AddMinutes(5)).Entries;

            Assert.Equal(3, all.Count);

            // GetEntries returns descending order; reverse so we can assert in call order.
            var ordered = all.OrderBy(e => e.Timestamp).ToList();

            Assert.Equal(AuditEventType.UserAdded, ordered[0].EventType);
            Assert.Equal(AuditEventType.UserUpdated, ordered[1].EventType);
            Assert.Equal(AuditEventType.UserRemoved, ordered[2].EventType);

            // Actor and target user are present in every entry
            Assert.Equal(actor, ordered[0].Details["AddedBy"]);
            Assert.Equal(targetUser, ordered[0].Details["AddedUser"]);

            Assert.Equal(actor, ordered[1].Details["UpdatedBy"]);
            Assert.Equal(targetUser, ordered[1].Details["UpdatedUser"]);

            Assert.Equal(actor, ordered[2].Details["RemovedBy"]);
            Assert.Equal(targetUser, ordered[2].Details["RemovedUser"]);

            // Assert: chain integrity — no breaks
            Assert.False(audit.ChainBroken,
                "Audit chain should not be broken after RBAC mutation events.");

            // Verify chain on demand
            var chainResult = audit.VerifyChain("test");
            Assert.True(chainResult.Intact,
                "On-demand chain verification must pass after 3 RBAC mutation entries.");
            // 3 RBAC entries + 1 AuditChainVerified entry emitted by VerifyChain itself
            Assert.True(chainResult.EntryCount >= 3,
                $"Expected at least 3 entries, got {chainResult.EntryCount}.");
        }
    }
}
