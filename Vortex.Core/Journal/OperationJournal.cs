using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Data;
using Vortex.Core.Tags;

namespace Vortex.Core.Journal;

public static class OperationKind
{
    public const string Import = "import";
    public const string DeleteOriginal = "delete_original";
}

public static class OperationStatus
{
    public const string Started = "started";      // операция идёт (или прервалась сбоем)
    public const string Completed = "completed";  // выполнена, можно отменить
    public const string Undone = "undone";        // отменена
    public const string Failed = "failed";        // не удалась или прервана
}

public sealed record OperationRecord(
    long Id,
    string Kind,
    string Status,
    string? BatchId,
    string StartedAt,
    string? FinishedAt,
    string? SourcePath,
    long? FileId,
    string? RelPath,
    string? ContentHash,
    string? Note,
    long? ParentId);

/// <summary>Журнал операций в SQLite: что делали с файлами, чем кончилось, что можно отменить.</summary>
public sealed class OperationJournal
{
    private const string Columns =
        "id, kind, status, batch_id, started_at, finished_at, source_path, file_id, rel_path, content_hash, note, parent_id";

    private readonly VortexDatabase _db;

    public OperationJournal(VortexDatabase db) => _db = db;

    /// <summary>Записывает начало операции. Возвращает её id.</summary>
    public long Begin(string kind, string? sourcePath, string? batchId = null,
        long? parentId = null, string? relPath = null, string? contentHash = null)
    {
        using var conn = _db.OpenConnection();
        Run(conn, null,
            "INSERT INTO operations (kind, status, batch_id, started_at, source_path, parent_id, rel_path, content_hash) " +
            "VALUES ($k, 'started', $b, $t, $s, $p, $r, $h)",
            ("$k", kind), ("$b", batchId), ("$t", Now()), ("$s", sourcePath),
            ("$p", parentId), ("$r", relPath), ("$h", contentHash));
        return LastInsertId(conn);
    }

    /// <summary>
    /// Одной транзакцией: создаёт запись в files и помечает операцию завершённой.
    /// Либо произошло и то и другое, либо ничего. Возвращает id записи файла.
    /// </summary>
    public long CompleteImport(long operationId, ImportedFile file, IReadOnlyList<string>? systemTags = null)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        var now = Now();

        Run(conn, tx,
            "INSERT INTO files (name, rel_path, source, size_bytes, content_hash, added_at) " +
            "VALUES ($n, $r, 'local', $sz, $h, $t)",
            ("$n", Path.GetFileName(file.FullPath)), ("$r", file.RelativePath),
            ("$sz", file.SizeBytes), ("$h", file.Sha256), ("$t", now));
        var fileId = LastInsertId(conn);

        if (systemTags is not null)
        {
            foreach (var tag in systemTags)
            {
                var tagId = TagStore.EnsureTag(conn, tx, tag, "system");
                TagStore.Attach(conn, tx, fileId, tagId, "system");
            }
        }

        var changed = Run(conn, tx,
            "UPDATE operations SET status = 'completed', finished_at = $t, file_id = $f, " +
            "rel_path = $r, content_hash = $h WHERE id = $id AND status = 'started'",
            ("$t", now), ("$f", fileId), ("$r", file.RelativePath), ("$h", file.Sha256), ("$id", operationId));
        if (changed != 1)
            throw new InvalidOperationException($"Операция {operationId} не в статусе «начата».");

        tx.Commit();
        return fileId;
    }

    public void MarkFailed(long operationId, string note)
        => SetStatus(operationId, OperationStatus.Started, OperationStatus.Failed, note);

    /// <summary>Меняет статус, только если операция сейчас в ожидаемом статусе. Возвращает, получилось ли.</summary>
    public bool SetStatus(long operationId, string fromStatus, string toStatus, string? note)
    {
        using var conn = _db.OpenConnection();
        return Run(conn, null,
            "UPDATE operations SET status = $to, finished_at = $t, note = $n WHERE id = $id AND status = $from",
            ("$to", toStatus), ("$t", Now()), ("$n", note), ("$id", operationId), ("$from", fromStatus)) == 1;
    }

    /// <summary>Отмена импорта одной транзакцией: удаляет запись файла (теги уходят каскадом) и помечает операцию отменённой.</summary>
    public void MarkUndone(long operationId, string note)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        Run(conn, tx,
            "DELETE FROM files WHERE id = (SELECT file_id FROM operations WHERE id = $id)",
            ("$id", operationId));

        var changed = Run(conn, tx,
            "UPDATE operations SET status = 'undone', finished_at = $t, file_id = NULL, note = $n " +
            "WHERE id = $id AND status = 'completed'",
            ("$t", Now()), ("$n", note), ("$id", operationId));
        if (changed != 1)
            throw new InvalidOperationException($"Операцию {operationId} нельзя пометить отменённой.");

        tx.Commit();
    }

    /// <summary>Операции, которые остались «начатыми» (сбой, закрытие приложения), помечает как прерванные.</summary>
    public int FailInterrupted()
    {
        using var conn = _db.OpenConnection();
        return Run(conn, null,
            "UPDATE operations SET status = 'failed', finished_at = $t, " +
            "note = 'Прервано: приложение закрылось до завершения' WHERE status = 'started'",
            ("$t", Now()));
    }

    public OperationRecord? Get(long id)
        => Query("WHERE id = $id", ("$id", id)).FirstOrDefault();

    public IReadOnlyList<OperationRecord> GetBatch(string batchId)
        => Query("WHERE batch_id = $b ORDER BY id", ("$b", batchId));

    public IReadOnlyList<OperationRecord> GetChildren(long parentId)
        => Query("WHERE parent_id = $p ORDER BY id", ("$p", parentId));

    public IReadOnlyList<OperationRecord> GetStarted()
        => Query("WHERE status = 'started' ORDER BY id");

    public IReadOnlyList<OperationRecord> Recent(int limit = 50)
        => Query("ORDER BY id DESC LIMIT $l", ("$l", limit));

    // ---- вспомогательное ----

    private List<OperationRecord> Query(string tail, params (string Name, object? Value)[] ps)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM operations {tail}";
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

        var list = new List<OperationRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new OperationRecord(
                r.GetInt64(0), r.GetString(1), r.GetString(2), Str(r, 3), r.GetString(4), Str(r, 5),
                Str(r, 6), Long(r, 7), Str(r, 8), Str(r, 9), Str(r, 10), Long(r, 11)));
        }
        return list;
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static long? Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    private static int Run(SqliteConnection conn, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] ps)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    private static long LastInsertId(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_insert_rowid()";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string Now() => DateTime.UtcNow.ToString("O");
}