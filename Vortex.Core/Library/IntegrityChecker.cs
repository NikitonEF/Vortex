using Vortex.Core.Import;
using Vortex.Data;

namespace Vortex.Core.Library;

public enum IntegrityIssueKind
{
    MissingFile,     // запись в базе есть, файла на диске нет
    UntrackedFile,   // файл в Library есть, записи в базе нет
    SizeMismatch,    // файл есть, но размер не тот, что в базе
    HashMismatch     // размер тот же, но содержимое изменилось (только при проверке содержимого)
}

public sealed record IntegrityIssue(IntegrityIssueKind Kind, string RelPath, long? FileId, string Message);

public sealed record IntegrityReport(
    int FilesInDatabase,
    int FilesOnDisk,
    IReadOnlyList<IntegrityIssue> Issues,
    bool HashesVerified,
    bool WasCancelled,
    int StaleTemporaryFiles)
{
    public bool IsClean => Issues.Count == 0 && !WasCancelled;

    public int Count(IntegrityIssueKind kind) => Issues.Count(i => i.Kind == kind);

    /// <summary>Итог одной строкой.</summary>
    public string Summary()
    {
        var text = $"Проверено: в базе {FilesInDatabase}, на диске {FilesOnDisk}";
        if (WasCancelled) text += " (проверка отменена)";

        if (Issues.Count == 0)
        {
            text += WasCancelled ? "" : ". Расхождений нет" + (HashesVerified ? " (содержимое проверено)" : "");
        }
        else
        {
            var parts = new List<string>();
            AddPart(parts, IntegrityIssueKind.UntrackedFile, "файлов без записи");
            AddPart(parts, IntegrityIssueKind.MissingFile, "записей без файла");
            AddPart(parts, IntegrityIssueKind.SizeMismatch, "другой размер");
            AddPart(parts, IntegrityIssueKind.HashMismatch, "содержимое изменено");
            text += ". Расхождения: " + string.Join(", ", parts);
        }

        if (StaleTemporaryFiles > 0)
            text += $". Недокопированных временных файлов: {StaleTemporaryFiles}";

        return text;
    }

    /// <summary>Строки подробностей по расхождениям. Если их больше max, в конце «…и ещё N».</summary>
    public IReadOnlyList<string> Lines(int max = 8)
    {
        var lines = Issues.Select(i => i.Message).ToList();
        if (lines.Count <= max) return lines;

        var shown = lines.Take(max).ToList();
        shown.Add($"…и ещё {lines.Count - max}");
        return shown;
    }

    private void AddPart(List<string> parts, IntegrityIssueKind kind, string label)
    {
        var n = Count(kind);
        if (n > 0) parts.Add($"{label}: {n}");
    }
}

/// <summary>
/// Сверяет базу и папку Library. Только отчёт: ничего не исправляет и не удаляет.
/// Закрывает «окно сбоя» между переносом копии в Library и записью в базу (файл без записи),
/// а также ручное удаление и изменение файлов в обход Vortex.
/// </summary>
public sealed class IntegrityChecker
{
    private readonly VortexDatabase _db;
    private readonly LibraryPaths _library;

    public IntegrityChecker(VortexDatabase db, LibraryPaths library)
    {
        _db = db;
        _library = library;
    }

    /// <summary>
    /// Быстрая проверка: наличие файлов и размеры. verifyHashes: дополнительно пересчитать SHA-256 (долго).
    /// Отмена не бросает исключение: возвращается отчёт о том, что успели найти, с WasCancelled.
    /// Вызывать из фонового потока (синхронное чтение базы и обход папок).
    /// </summary>
    public async Task<IntegrityReport> CheckAsync(
        bool verifyHashes = false, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var issues = new List<IntegrityIssue>();
        var cancelled = false;
        var hashesVerified = false;

        var rows = ReadDatabase();
        var disk = ReadDisk();

        try
        {
            ct.ThrowIfCancellationRequested();

            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toHash = new List<(long Id, string Rel, string Hash)>();

            foreach (var row in rows)
            {
                known.Add(row.RelPath);

                if (!disk.TryGetValue(row.RelPath, out var length))
                {
                    issues.Add(new IntegrityIssue(IntegrityIssueKind.MissingFile, row.RelPath, row.Id,
                        $"Есть запись, но нет файла: {row.RelPath}"));
                }
                else if (length != row.SizeBytes)
                {
                    issues.Add(new IntegrityIssue(IntegrityIssueKind.SizeMismatch, row.RelPath, row.Id,
                        $"Размер не совпадает: {row.RelPath} (в базе {row.SizeBytes} Б, на диске {length} Б)"));
                }
                else if (verifyHashes && row.Hash is not null)
                {
                    toHash.Add((row.Id, row.RelPath, row.Hash));
                }
            }

            foreach (var rel in disk.Keys)
            {
                if (!known.Contains(rel))
                    issues.Add(new IntegrityIssue(IntegrityIssueKind.UntrackedFile, rel, null,
                        $"Файл без записи в базе: {rel}"));
            }

            if (verifyHashes)
            {
                for (var i = 0; i < toHash.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report((i, toHash.Count));

                    var (id, rel, expected) = toHash[i];
                    try
                    {
                        var actual = await FileHasher.ComputeSha256Async(Path.Combine(_library.LibraryDir, rel), null, ct);
                        if (!string.Equals(actual, expected, StringComparison.Ordinal))
                            issues.Add(new IntegrityIssue(IntegrityIssueKind.HashMismatch, rel, id,
                                $"Содержимое изменилось: {rel}"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        issues.Add(new IntegrityIssue(IntegrityIssueKind.HashMismatch, rel, id,
                            $"Не удалось прочитать для проверки содержимого: {rel}"));
                    }
                }

                progress?.Report((toHash.Count, toHash.Count));
                hashesVerified = true;
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        var ordered = issues
            .OrderBy(i => i.Kind)
            .ThenBy(i => i.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new IntegrityReport(rows.Count, disk.Count, ordered, hashesVerified, cancelled, CountStaleTemporaryFiles());
    }

    private List<(long Id, string RelPath, long SizeBytes, string? Hash)> ReadDatabase()
    {
        var rows = new List<(long, string, long, string?)>();

        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, rel_path, size_bytes, content_hash FROM files";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3)));

        return rows;
    }

    /// <summary>Файлы Library: относительный путь и размер. Скрытые и системные (desktop.ini, Thumbs.db) не считаются.</summary>
    private Dictionary<string, long> ReadDisk()
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var dir = _library.LibraryDir;
        if (!Directory.Exists(dir)) return result;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };

        foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", options))
            result[Path.GetRelativePath(dir, file.FullName)] = file.Length;

        return result;
    }

    private int CountStaleTemporaryFiles()
    {
        var tmp = Path.Combine(_library.ServiceDir, "tmp");
        return Directory.Exists(tmp) ? Directory.GetFiles(tmp).Length : 0;
    }
}