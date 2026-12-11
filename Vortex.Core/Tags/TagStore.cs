using Microsoft.Data.Sqlite;
using Vortex.Data;

namespace Vortex.Core.Tags;

public sealed record FileTag(string Name, string Kind, string Source, double? Confidence);

/// <summary>
/// Операции с тегами внутри уже открытого соединения и транзакции:
/// нужны, чтобы запись файла и его тегов происходила одной транзакцией.
/// </summary>
public static class TagStore
{
    /// <summary>Находит тег по нормализованному имени или создаёт. Возвращает id.</summary>
    public static long EnsureTag(SqliteConnection conn, SqliteTransaction? tx, string name, string kind = "system")
    {
        var display = TagNames.Display(name);
        var norm = TagNames.Normalize(name);

        var id = ScalarOrNull(conn, tx, "SELECT id FROM tags WHERE name_norm = $n", ("$n", norm));
        if (id is not null) return id.Value;

        // Строки, созданные до миграции 4 (без name_norm): дозаполняем ключ
        id = ScalarOrNull(conn, tx, "SELECT id FROM tags WHERE name = $d AND name_norm IS NULL", ("$d", display));
        if (id is not null)
        {
            Run(conn, tx, "UPDATE tags SET name_norm = $n WHERE id = $id", ("$n", norm), ("$id", id.Value));
            return id.Value;
        }

        Run(conn, tx, "INSERT INTO tags (name, kind, name_norm) VALUES ($d, $k, $n)",
            ("$d", display), ("$k", kind), ("$n", norm));
        return ScalarOrNull(conn, tx, "SELECT last_insert_rowid()")!.Value;
    }

    /// <summary>Привязывает тег к файлу. Повторная привязка не ошибка.</summary>
    public static void Attach(SqliteConnection conn, SqliteTransaction? tx,
        long fileId, long tagId, string source = "system", double? confidence = null)
    {
        Run(conn, tx,
            "INSERT OR IGNORE INTO file_tags (file_id, tag_id, source, confidence) VALUES ($f, $t, $s, $c)",
            ("$f", fileId), ("$t", tagId), ("$s", source), ("$c", confidence));
    }

    private static void Run(SqliteConnection conn, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] ps)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static long? ScalarOrNull(SqliteConnection conn, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] ps)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToInt64(result);
    }
}

/// <summary>Чтение тегов (отдельными короткими соединениями).</summary>
public sealed class TagRepository
{
    private readonly VortexDatabase _db;

    public TagRepository(VortexDatabase db) => _db = db;

    public IReadOnlyList<FileTag> GetFileTags(long fileId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT t.name, t.kind, ft.source, ft.confidence " +
            "FROM file_tags ft JOIN tags t ON t.id = ft.tag_id " +
            "WHERE ft.file_id = $f ORDER BY t.name";
        cmd.Parameters.AddWithValue("$f", fileId);

        var list = new List<FileTag>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new FileTag(r.GetString(0), r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetDouble(3)));
        return list;
    }

    /// <summary>Id тега по имени без учёта регистра и лишних пробелов.</summary>
    public long? FindTagId(string name)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM tags WHERE name_norm = $n";
        cmd.Parameters.AddWithValue("$n", TagNames.Normalize(name));
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToInt64(result);
    }
}