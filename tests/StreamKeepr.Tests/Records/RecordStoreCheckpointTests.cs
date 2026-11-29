using Microsoft.Data.Sqlite;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Tests.Records;

/// <summary>
/// <see cref="RecordStoreConnection.CheckpointWriteAheadLog(Microsoft.EntityFrameworkCore.IDbContextFactory{RecordStoreDbContext})"/>
/// against another checkpoint. SQLite answers a checkpoint that cannot take the checkpoint lock
/// with busy at once, without calling the busy handler, so two deletes (or a delete and SQLite's
/// automatic checkpoint) that finish together must not leave the log unemptied.
/// </summary>
public sealed class RecordStoreCheckpointTests : IDisposable
{
    private const int Rounds = 5;

    /// <summary>Enough log that copying it into the database holds the checkpoint lock for a while.</summary>
    private const int LogMegabytes = 16;

    private readonly TestRecordStore _store = new();

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task Concurrent_checkpoints_both_empty_the_write_ahead_log()
    {
        await _store.StartAsync();

        for (int round = 0; round < Rounds; round++)
        {
            // Kept open so closing it (the last connection) does not checkpoint the log itself.
            using SqliteConnection writer = FillWriteAheadLog();

            using var ready = new Barrier(2);
            Task<bool>[] checkpoints =
            [
                Task.Run(() => CheckpointAfter(ready)),
                Task.Run(() => CheckpointAfter(ready)),
            ];
            bool[] emptied = await Task.WhenAll(checkpoints);

            Assert.All(emptied, Assert.True);
            Assert.Equal(0, new FileInfo(_store.DatabasePath + "-wal").Length);
        }
    }

    private bool CheckpointAfter(Barrier ready)
    {
        ready.SignalAndWait();
        return RecordStoreConnection.CheckpointWriteAheadLog(_store.Contexts);
    }

    private SqliteConnection FillWriteAheadLog()
    {
        var connection = new SqliteConnection(
            RecordStoreConnection.ConnectionString(_store.DatabasePath, SqliteOpenMode.ReadWrite));
        connection.Open();
        RecordStoreConnection.ApplyPragmas(connection);

        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "PRAGMA wal_autocheckpoint = 0;" +
            "CREATE TABLE IF NOT EXISTS checkpoint_filler (data BLOB NOT NULL);" +
            "DELETE FROM checkpoint_filler;" +
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n " +
            $"WHERE i < {LogMegabytes * 16}) INSERT INTO checkpoint_filler (data) SELECT randomblob(65536) FROM n;";
        command.ExecuteNonQuery();
        return connection;
    }
}
