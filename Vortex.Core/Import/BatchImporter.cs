using Vortex.Core.Library;

namespace Vortex.Core.Import;

public enum BatchItemStatus
{
    Imported,
    Skipped,    // не ошибка: например, файл уже лежит внутри библиотеки
    Failed,
    Duplicate   // такой файл уже есть в библиотеке, пропущен
}

/// <summary>Что делать с файлами, которые уже есть в библиотеке.</summary>
public enum DuplicateHandling
{
    ImportAnyway,
    Skip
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

/// <summary>Результат подготовки: что будет импортировано и какие файлы уже есть в библиотеке.</summary>
public sealed record BatchPlan(
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Missing,
    IReadOnlyDictionary<string, DuplicateOf> Duplicates,
    bool WasCancelled)
{
    public int TotalCount => Files.Count + Missing.Count;
}

public sealed record BatchResult(string BatchId, IReadOnlyList<BatchItemResult> Items, int Total, bool WasCancelled)
{
    public int ImportedCount => Items.Count(i => i.Status == BatchItemStatus.Imported);
    public int SkippedCount => Items.Count(i => i.Status == BatchItemStatus.Skipped);
    public int DuplicateCount => Items.Count(i => i.Status == BatchItemStatus.Duplicate);
    public int FailedCount => Items.Count(i => i.Status == BatchItemStatus.Failed);
    public int OriginalsDeletedCount => Items.Count(i => i.OriginalDeleted);

    /// <summary>Итог одной строкой: «Импортировано: 98, дубликатов пропущено: 1, с ошибкой: 1».</summary>
    public string Summary()
    {
        if (Total == 0) return WasCancelled ? "Импорт отменён" : "Нет файлов для импорта";

        var parts = new List<string> { $"Импортировано: {ImportedCount}" };
        if (SkippedCount > 0) parts.Add($"пропущено: {SkippedCount}");
        if (DuplicateCount > 0) parts.Add($"дубликатов пропущено: {DuplicateCount}");
        if (FailedCount > 0) parts.Add($"с ошибкой: {FailedCount}");
        if (OriginalsDeletedCount > 0) parts.Add($"оригиналов удалено: {OriginalsDeletedCount}");

        var text = string.Join(", ", parts);
        return WasCancelled ? $"{text} (отменено, обработано {Items.Count} из {Total})" : text;
    }

    /// <summary>Строки с подробностями: ошибки, пропуски и заметки. Дубликаты не перечисляются (их число в итоге).</summary>
    public IReadOnlyList<string> DetailLines(int max = 5)
    {
        var lines = Items
            .Where(i => i.Message is not null && i.Status != BatchItemStatus.Duplicate)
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
/// Двухшаговый режим: AnalyzeAsync находит дубликаты, пользователь решает, ImportAsync(plan, ...) выполняет.
/// </summary>
public sealed class BatchImporter
{
    private readonly ImportService _service;
    private readonly LibraryPaths _library;
    private readonly DuplicateFinder? _duplicates;

    public BatchImporter(ImportService service, LibraryPaths library, DuplicateFinder? duplicates = null)
    {
        _service = service;
        _library = library;
        _duplicates = duplicates;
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

    /// <summary>
    /// Шаг 1: раскрывает список и находит файлы, которые уже есть в библиотеке (по хешу).
    /// Прогресс: «обработано Done из Total» по файлам.
    /// </summary>
    public async Task<BatchPlan> AnalyzeAsync(
        IEnumerable<string> paths, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var duplicates = new Dictionary<string, DuplicateOf>(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> files;
        IReadOnlyList<string> missing;
        try
        {
            (files, missing) = Expand(paths, ct);
        }
        catch (OperationCanceledException)
        {
            return new BatchPlan(Array.Empty<string>(), Array.Empty<string>(), duplicates, WasCancelled: true);
        }

        if (_duplicates is null)
            return new BatchPlan(files, missing, duplicates, WasCancelled: false);

        for (var i = 0; i < files.Count; i++)
        {
            if (ct.IsCancellationRequested)
                return new BatchPlan(files, missing, duplicates, WasCancelled: true);

            var file = files[i];
            progress?.Report(new BatchProgress(i, files.Count, Path.GetFileName(file), 0, 0, 0, 0));

            if (IsInsideLibrary(file)) continue;

            try
            {
                var duplicate = await _duplicates.FindAsync(file, ct);
                if (duplicate is not null) duplicates[file] = duplicate;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new BatchPlan(files, missing, duplicates, WasCancelled: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Файл не прочитать (занят, нет доступа): не дубликат; при импорте об этом сообщит обычная ошибка
            }
        }

        return new BatchPlan(files, missing, duplicates, WasCancelled: false);
    }

    /// <summary>Импорт без проверки дубликатов.</summary>
    public Task<BatchResult> ImportAsync(
        IEnumerable<string> paths, bool deleteOriginal = false,
        IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        IReadOnlyList<string> files;
        IReadOnlyList<string> missing;
        try
        {
            (files, missing) = Expand(paths, ct);
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(new BatchResult(Guid.NewGuid().ToString("N"), new List<BatchItemResult>(), 0, WasCancelled: true));
        }

        return RunAsync(files, missing, knownDuplicates: null, skipDuplicates: false, deleteOriginal, progress, ct);
    }

    /// <summary>Шаг 2: импорт по результатам AnalyzeAsync с выбранной политикой для дубликатов.</summary>
    public Task<BatchResult> ImportAsync(
        BatchPlan plan, DuplicateHandling duplicates, bool deleteOriginal = false,
        IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
        => RunAsync(plan.Files, plan.Missing, plan.Duplicates,
            skipDuplicates: duplicates == DuplicateHandling.Skip, deleteOriginal, progress, ct);

    private async Task<BatchResult> RunAsync(
        IReadOnlyList<string> files, IReadOnlyList<string> missing,
        IReadOnlyDictionary<string, DuplicateOf>? knownDuplicates, bool skipDuplicates,
        bool deleteOriginal, IProgress<BatchProgress>? progress, CancellationToken ct)
    {
        var batchId = Guid.NewGuid().ToString("N");
        var items = new List<BatchItemResult>();

        foreach (var path in missing)
            items.Add(new BatchItemResult(path, BatchItemStatus.Failed, "Файл или папка не найдены"));

        var total = files.Count + missing.Count;
        var done = missing.Count;
        int imported = 0, skipped = 0, failed = missing.Count;
        var cancelled = false;

        // Для поиска дубликатов внутри самого пакета: размер -> (хеш, имя) уже импортированных файлов
        var importedBySize = new Dictionary<long, List<(string Hash, string Name)>>();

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

            if (skipDuplicates)
            {
                string? duplicateName = null;

                if (knownDuplicates is not null && knownDuplicates.TryGetValue(file, out var known))
                {
                    duplicateName = known.Name;
                }
                else
                {
                    try
                    {
                        duplicateName = await FindDuplicateInBatchAsync(file, importedBySize, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Не прочитать: пусть импорт сам сообщит ошибку
                    }
                }

                if (duplicateName is not null)
                {
                    items.Add(new BatchItemResult(file, BatchItemStatus.Duplicate,
                        $"Дубликат: уже есть в библиотеке как «{duplicateName}»"));
                    skipped++;
                    done++;
                    progress?.Report(new BatchProgress(done, total, name, 0, imported, skipped, failed));
                    continue;
                }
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

                if (skipDuplicates && result.Imported.SizeBytes > 0)
                {
                    if (!importedBySize.TryGetValue(result.Imported.SizeBytes, out var list))
                        importedBySize[result.Imported.SizeBytes] = list = new List<(string, string)>();
                    list.Add((result.Imported.Sha256, Path.GetFileName(result.Imported.FullPath)));
                }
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

    /// <summary>Имя уже импортированного в этом пакете файла с тем же содержимым или null. Хеш считается только при совпадении размера.</summary>
    private static async Task<string?> FindDuplicateInBatchAsync(
        string file, Dictionary<long, List<(string Hash, string Name)>> importedBySize, CancellationToken ct)
    {
        var size = SafeLength(file);
        if (size == 0 || !importedBySize.TryGetValue(size, out var candidates)) return null;

        var hash = await FileHasher.ComputeSha256Async(file, null, ct);
        foreach (var candidate in candidates)
        {
            if (string.Equals(candidate.Hash, hash, StringComparison.Ordinal))
                return candidate.Name;
        }
        return null;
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