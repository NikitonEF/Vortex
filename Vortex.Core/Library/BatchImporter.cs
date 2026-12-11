using Vortex.Core.Library;

namespace Vortex.Core.Import;

public enum BatchItemStatus
{
    Imported,
    Skipped,   // не ошибка: например, файл уже лежит внутри библиотеки
    Failed
}

public sealed record BatchItemResult(
    string SourcePath,
    BatchItemStatus Status,
    string? Message = null,
    bool OriginalDeleted = false);

/// <summary>Прогресс пакета: Done файлов уже обработано, текущий файл скопирован на CurrentFileFraction.</summary>
public sealed record BatchProgress(
    int Done, int Total, string CurrentFile, double CurrentFileFraction,
    int Imported, int Skipped, int Failed)
{
    public double OverallFraction
        => Total == 0 ? 0 : Math.Min(1.0, (Done + CurrentFileFraction) / Total);
}

public sealed record BatchResult(string BatchId, IReadOnlyList<BatchItemResult> Items, int Total, bool WasCancelled)
{
    public int ImportedCount => Items.Count(i => i.Status == BatchItemStatus.Imported);
    public int SkippedCount => Items.Count(i => i.Status == BatchItemStatus.Skipped);
    public int FailedCount => Items.Count(i => i.Status == BatchItemStatus.Failed);
    public int OriginalsDeletedCount => Items.Count(i => i.OriginalDeleted);

    /// <summary>Итог одной строкой: «Импортировано: 98, пропущено: 1, с ошибкой: 1».</summary>
    public string Summary()
    {
        if (Total == 0) return WasCancelled ? "Импорт отменён" : "Нет файлов для импорта";

        var parts = new List<string> { $"Импортировано: {ImportedCount}" };
        if (SkippedCount > 0) parts.Add($"пропущено: {SkippedCount}");
        if (FailedCount > 0) parts.Add($"с ошибкой: {FailedCount}");
        if (OriginalsDeletedCount > 0) parts.Add($"оригиналов удалено: {OriginalsDeletedCount}");

        var text = string.Join(", ", parts);
        return WasCancelled ? $"{text} (отменено, обработано {Items.Count} из {Total})" : text;
    }

    /// <summary>Строки с подробностями: ошибки, пропуски и заметки (например, почему оригинал не удалён).</summary>
    public IReadOnlyList<string> DetailLines(int max = 5)
    {
        var lines = Items
            .Where(i => i.Message is not null)
            .Select(i => $"{Path.GetFileName(i.SourcePath)}: {i.Message}")
            .ToList();

        if (lines.Count <= max) return lines;

        var extra = lines.Count - max;
        var shown = lines.Take(max).ToList();
        shown.Add($"…и ещё {extra}");
        return shown;
    }
}

/// <summary>
/// Пакетный импорт: принимает файлы и папки (папки раскрываются рекурсивно), импортирует по одному
/// с общим batch_id. Ошибка одного файла не останавливает остальные. Отмена не бросает исключение:
/// возвращается результат с WasCancelled, уже импортированное остаётся и откатывается ImportService.UndoBatchAsync.
/// Вызывать из фонового потока (Task.Run): метод делает синхронную работу с базой и хешированием.
/// </summary>
public sealed class BatchImporter
{
    private readonly ImportService _service;
    private readonly LibraryPaths _library;

    public BatchImporter(ImportService service, LibraryPaths library)
    {
        _service = service;
        _library = library;
    }

    /// <summary>
    /// Раскрывает список в файлы. Папки обходятся рекурсивно; скрытые, системные файлы и ссылки внутри папок
    /// пропускаются (файл, названный явно, берётся всегда). Повторы убираются. Несуществующие пути возвращаются отдельно.
    /// </summary>
    public static (IReadOnlyList<string> Files, IReadOnlyList<string> Missing) Expand(
        IEnumerable<string> paths, CancellationToken ct = default)
    {
        var files = new List<string>();
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };

        foreach (var raw in paths)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(raw);

            if (File.Exists(path))
            {
                if (seen.Add(path)) files.Add(path);
            }
            else if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    if (seen.Add(file)) files.Add(file);
                }
            }
            else
            {
                missing.Add(path);
            }
        }

        return (files, missing);
    }

    public async Task<BatchResult> ImportAsync(
        IEnumerable<string> paths, bool deleteOriginal = false,
        IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var batchId = Guid.NewGuid().ToString("N");
        var items = new List<BatchItemResult>();

        IReadOnlyList<string> files;
        IReadOnlyList<string> missing;
        try
        {
            (files, missing) = Expand(paths, ct);
        }
        catch (OperationCanceledException)
        {
            return new BatchResult(batchId, items, 0, WasCancelled: true);
        }

        foreach (var path in missing)
            items.Add(new BatchItemResult(path, BatchItemStatus.Failed, "Файл или папка не найдены"));

        var total = files.Count + missing.Count;
        var done = missing.Count;
        int imported = 0, skipped = 0, failed = missing.Count;
        var cancelled = false;

        progress?.Report(new BatchProgress(done, total, "", 0, imported, skipped, failed));

        foreach (var file in files)
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }

            var name = Path.GetFileName(file);

            if (IsInsideLibrary(file))
            {
                items.Add(new BatchItemResult(file, BatchItemStatus.Skipped, "Файл уже находится в библиотеке Vortex"));
                skipped++;
                done++;
                progress?.Report(new BatchProgress(done, total, name, 0, imported, skipped, failed));
                continue;
            }

            var size = SafeLength(file);
            var fileProgress = progress is null
                ? null
                : new InlineProgress(bytes => progress.Report(new BatchProgress(
                    done, total, name, size > 0 ? Math.Min(1.0, (double)bytes / size) : 1.0,
                    imported, skipped, failed)));

            try
            {
                var result = await _service.ImportAsync(file, batchId, deleteOriginal, fileProgress, ct);
                items.Add(new BatchItemResult(file, BatchItemStatus.Imported, result.DeleteNote, result.OriginalDeleted));
                imported++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                items.Add(new BatchItemResult(file, BatchItemStatus.Failed, ex.Message));
                failed++;
            }

            done++;
            progress?.Report(new BatchProgress(done, total, name, 0, imported, skipped, failed));
        }

        return new BatchResult(batchId, items, total, cancelled);
    }

    private bool IsInsideLibrary(string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(_library.Root) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    /// <summary>Прогресс без постановки в очередь: вызывается сразу, в порядке событий.</summary>
    private sealed class InlineProgress : IProgress<long>
    {
        private readonly Action<long> _action;
        public InlineProgress(Action<long> action) => _action = action;
        public void Report(long value) => _action(value);
    }
}