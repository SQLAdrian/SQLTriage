/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Capacity;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A3 fix round 1, group f3 (pages and stores). BEHAVIOUR facts for the gate
/// findings that needed a store on disk.
///
/// <para><b>UI-04 (K8: error words say what happened).</b> INVARIANT: <b>a store probe that fails for a reason of the
/// moment is never classed as "keyed differently or corrupt".</b> SQLite error 15 (the locking-protocol code) is what
/// SQLite answers when it gives up a race for the WAL-index locks after its own retries. On 3f2f263d
/// SqliteCipherHelper.IsKeyValid classed it with the corrupt codes: the store was REFUSED, the refusal was latched for
/// the life of the process, and pages said "The history store was refused: its key is missing or does not open it."
/// about a store whose key was fine. It now joins busy and locked: rethrown, no refusal, no latch.</para>
///
/// <para><b>How the lock is made (the gate judge's shape, a3/ui/locker.py).</b> SQLite's WAL-index locks are byte-range
/// locks on bytes 120 to 127 of the <c>-shm</c> file. A second handle in this process holds all eight, so every reader
/// meets a held lock, retries, and gives up with error 15. Measured with plain SQLite 3.50.4 on this box: the read
/// gives up after about 11 s, and reads at once when the bytes are released. So this fact takes about 11 s; that wait
/// is SQLite's own and cannot be shortened from here.</para>
///
/// <para>Every file is made under this class's own temp folder. Nothing is new product surface: the file compiles on
/// the base and fails there by assertion.</para>
/// </summary>
public sealed class A3FixPagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlt-a3-f3-" + Guid.NewGuid().ToString("N"));

    public A3FixPagesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup: a temp folder left behind fails no fact */ }
    }

    [Fact]
    public void UI_04_a_store_whose_WAL_index_locks_are_held_could_not_be_read_just_now_and_reads_again_once_released()
    {
        // An unlisted file name: SqliteCipherHelper refuses to re-initialise it, as it does the stores that hold
        // operator-entered data. So the wrong class shows as a refusal (and a latch), never as a silent empty store.
        var path = Path.Combine(_dir, $"ch-{Guid.NewGuid():N}.db");
        var store = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, path);
        store.SetConfig("global_enabled", "1");
        var before = store.GetConfig("global_enabled");
        Assert.True(!before.CouldNotRead && before.Value == "1", "fixture: the store must read what was saved before the lock");

        // A connection of this test's own keeps the store open, so its WAL index (the -shm file) exists and is valid
        // for the whole test, as it is in a running app. It is idle: an idle connection holds none of the eight bytes.
        using var keeper = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWrite");
        using (var touch = keeper.CreateCommand())
        {
            touch.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            touch.ExecuteScalar();
        }
        var shmPath = path + "-shm";
        Assert.True(File.Exists(shmPath), "fixture: the store has no -shm file, so it is not in WAL mode and this shape cannot be made");

        HistoryRead<string?> held;
        using (var shm = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            shm.Lock(120, 8);   // SQLite's WAL-index lock bytes: write, checkpoint, recover and the five read marks
            try
            {
                held = store.GetConfig("global_enabled");
            }
            finally
            {
                shm.Unlock(120, 8);
            }
        }

        Assert.True(held.CouldNotRead, "fixture: a read while the WAL-index locks are held must fail");
        Assert.False(held.StoreRefused,
            "UI-04: a lock race SQLite gave up on (error 15) was classed as a store whose key does not open it, and the store was refused");
        Assert.Equal(HistoryRead.CouldNotReadText, held.NoteText);

        // No latch and no re-initialise: the same process reads the same store, with what it held, once the lock is gone.
        var after = store.GetConfig("global_enabled");
        Assert.False(after.CouldNotRead,
            "UI-04: the store still cannot be read after the lock was released (a refusal latched for the life of the process)");
        Assert.Equal("1", after.Value);
    }
}
