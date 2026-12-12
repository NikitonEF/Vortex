using System.Globalization;
using Vortex.Data;

namespace Vortex.Core.Files;

public sealed record FileRow(long Id, string Name, string RelPath, long SizeBytes, DateTime AddedAtUtc);

public sealed record TagCount(long TagId, string Name, string Kind, int FileCount);

/// <summary>Чтение списка файлов и тегов для интерфейса.</summary>
public sealed class FileRepository
{
    private readonly VortexDatabase _db;

    public FileRepository(VortexDatabase db) => _db = db;

    public int CountFiles()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM files";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Теги, у которых есть хотя бы один файл, с количеством файлов. Сортировка по имени.</summary>
    public IReadOnlyList<TagCount> GetTagCounts()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT t.id, t.name, t.kind, COUNT(*) " +
            "FROM tags t JOIN file_tags ft ON ft.tag_id = t.id " +
            "GROUP BY t.id, t.name, t.kind";

        var list = new List<TagCount>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new TagCount(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3)));

        return list.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Файлы (новые сверху). tagId = null: все файлы, иначе только файлы с этим тегом.</summary>
    public IReadOnlyList<FileRow> GetFiles(long? tagId = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();

        if (tagId is null)
        {
            cmd.CommandText =
                "SELECT f.id, f.name, f.rel_path, f.size_bytes, f.added_at FROM files f " +
                "ORDER BY f.added_at DESC, f.id DESC";
        }
        else
        {
            cmd.CommandText =
                "SELECT f.id, f.name, f.rel_path, f.size_bytes, f.added_at " +
                "FROM files f JOIN file_tags ft ON ft.file_id = f.id " +
                "WHERE ft.tag_id = $t ORDER BY f.added_at DESC, f.id DESC";
            cmd.Parameters.AddWithValue("$t", tagId.Value);
        }

        var list = new List<FileRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var added = DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            list.Add(new FileRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), added));
        }
        return list;
    }
}