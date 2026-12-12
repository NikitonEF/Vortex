using Vortex.Core.Library;
using Vortex.Data;

namespace Vortex.Core.Import;

/// <summary>Файл в библиотеке, содержимое которого совпадает с проверяемым.</summary>
public sealed record DuplicateOf(long FileId, string Name, string RelPath);

/// <summary>Поиск точных дубликатов по SHA-256.</summary>
public sealed class DuplicateFinder
{
    private readonly VortexDatabase _db;
    private readonly LibraryPaths _library;

    public DuplicateFinder(VortexDatabase db, LibraryPaths library)
    {
        _db = db;
        _library = library;
    }

    /// <summary>
    /// Есть ли в библиотеке файл с тем же содержимым. Хеш источника считается, только если в базе есть файл
    /// того же размера. Пустые файлы дубликатами не считаются. Запись без файла на диске тоже не дубликат.
    /// Ошибки чтения источника (занят, нет доступа) пробрасываются.
    /// </summary>
    public async Task<DuplicateOf?> FindAsync(string sourcePath, CancellationToken ct = default)
    {
        var size = new FileInfo(sourcePath).Length;
        if (size == 0 || !HasFilesOfSize(size)) return null;

        var hash = await FileHasher.ComputeSha256Async(sourcePath, null, ct);
        return FindByHash(hash, size);
    }

    public DuplicateOf? FindByHash(string hash, long size)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id, name, rel_path FROM files WHERE size_bytes = $s AND content_hash = $h ORDER BY id";
        cmd.Parameters.AddWithValue("$s", size);
        cmd.Parameters.AddWithValue("$h", hash);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var relPath = r.GetString(2);
            if (File.Exists(Path.Combine(_library.LibraryDir, relPath)))
                return new DuplicateOf(r.GetInt64(0), r.GetString(1), relPath);
        }
        return null;
    }

    private bool HasFilesOfSize(long size)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM files WHERE size_bytes = $s LIMIT 1";
        cmd.Parameters.AddWithValue("$s", size);
        return cmd.ExecuteScalar() is not null;
    }
}