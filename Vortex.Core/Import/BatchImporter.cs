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

/// <summary>Параметры раскрытия перетащенных папок.</summary>
public sealed record ImportOptions(bool IncludeSubfolders = true, bool SkipProgramFolders = true);

/// <summary>Папка, которую не раскладывали на файлы, и причина.</summary>
public sealed record SkippedFolder(string FolderPath, string Reason);

/// <summary>Что делать с подозрительными папками (в них есть .exe, .dll и подобное, но уверенности нет).</summary>
public enum SuspiciousHandling
{
    ImportAnyway,
    Skip
}

/// <summary>Подозрительная папка и все файлы, найденные внутри неё (включая вложенные).</summary>
public sealed record SuspiciousFolder(string FolderPath, string Reason, IReadOnlyList<string> Files);

public sealed record ExpandResult(
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Missing,
    IReadOnlyList<SkippedFolder> SkippedFolders)
{
    public IReadOnlyList<SuspiciousFolder> SuspiciousFolders { get; init; } = Array.Empty<SuspiciousFolder>();

    /// <summary>Что осталось не тронутым и почему (вложенные папки, скрытые элементы).</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

public static class SkippedFolderText
{
    public static IReadOnlyList<string> Lines(IReadOnlyList<SkippedFolder> folders)
        => folders
            .Select(f => $"Папка «{Path.GetFileName(Path.TrimEndingDirectorySeparator(f.FolderPath))}» пропущена: {f.Reason}")
            .ToList();

    public static IReadOnlyList<string> SuspiciousLines(IReadOnlyList<SuspiciousFolder> folders)
        => folders
            .Select(f => $"«{Path.GetFileName(Path.TrimEndingDirectorySeparator(f.FolderPath))}»: {f.Reason}")
            .ToList();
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

    /// <summary>Папки, пропущенные как программы или проекты.</summary>
    public IReadOnlyList<SkippedFolder> SkippedFolders { get; init; } = Array.Empty<SkippedFolder>();

    /// <summary>Подозрительные папки: ждут решения пользователя.</summary>
    public IReadOnlyList<SuspiciousFolder> SuspiciousFolders { get; init; } = Array.Empty<SuspiciousFolder>();

    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>Одно решение для всех подозрительных папок: пропустить все или импортировать все.</summary>
    public BatchPlan ResolveSuspicious(SuspiciousHandling handling)
        => ResolveSuspicious(handling == SuspiciousHandling.Skip
            ? SuspiciousFolders.Select(s => s.FolderPath).ToList()
            : Array.Empty<string>());

    /// <summary>
    /// Решение по каждой папке: перечисленные пропускаются (их файлы исключаются из плана, а сами папки
    /// попадают в список пропущенных), остальные импортируются. Предупреждение при этом снимается.
    /// </summary>
    public BatchPlan ResolveSuspicious(IReadOnlyCollection<string> foldersToSkip)
    {
        if (SuspiciousFolders.Count == 0) return this;

        var skipSet = new HashSet<string>(foldersToSkip, StringComparer.OrdinalIgnoreCase);
        var skipping = SuspiciousFolders.Where(s => skipSet.Contains(s.FolderPath)).ToList();

        if (skipping.Count == 0)
            return this with { SuspiciousFolders = Array.Empty<SuspiciousFolder>() };

        var excluded = new HashSet<string>(skipping.SelectMany(s => s.Files), StringComparer.OrdinalIgnoreCase);
        var files = Files.Where(f => !excluded.Contains(f)).ToList();
        var duplicates = Duplicates
            .Where(kv => !excluded.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var skipped = SkippedFolders
            .Concat(skipping.Select(s => new SkippedFolder(s.FolderPath, s.Reason + " (пропущена по вашему решению)")))
            .ToList();

        return new BatchPlan(files, Missing, duplicates, WasCancelled)
        {
            SkippedFolders = skipped,
            Notes = Notes
        };
    }

    /// <summary>
    /// Решение по каждому дубликату: перечисленные файлы будут пропущены, остальные импортируются
    /// как обычные (для этого импорт по плану выполняется с политикой «пропускать»).
    /// </summary>
    public BatchPlan ResolveDuplicates(IReadOnlyCollection<string> filesToSkip)
    {
        var skipSet = new HashSet<string>(filesToSkip, StringComparer.OrdinalIgnoreCase);
        var kept = Duplicates
            .Where(kv => skipSet.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        return this with { Duplicates = kept };
    }
}

public sealed record BatchResult(string BatchId, IReadOnlyList<BatchItemResult> Items, int Total, bool WasCancelled)
{
    /// <summary>Папки, пропущенные как программы или проекты.</summary>
    public IReadOnlyList<SkippedFolder> SkippedFolders { get; init; } = Array.Empty<SkippedFolder>();

    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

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
        if (SkippedFolders.Count > 0) parts.Add($"пропущено папок: {SkippedFolders.Count}");

        var text = string.Join(", ", parts);
        return WasCancelled ? $"{text} (отменено, обработано {Items.Count} из {Total})" : text;
    }

    /// <summary>Строки с подробностями: ошибки, пропуски и заметки. Дубликаты не перечисляются (их число в итоге).</summary>
    public IReadOnlyList<string> DetailLines(int max = 5)
    {
        var lines = SkippedFolderText.Lines(SkippedFolders)
            .Concat(Notes)
            .Concat(Items
                .Where(i => i.Message is not null && i.Status != BatchItemStatus.Duplicate)
                .Select(i => $"{Path.GetFileName(i.SourcePath)}: {i.Message}"))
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

    private static readonly ImportOptions LegacyOptions = new(IncludeSubfolders: true, SkipProgramFolders: false);

    /// <summary>
    /// Раскрывает список в файлы: заходит во все вложенные папки, ничего не пропуская по признакам программ.
    /// Скрытые, системные файлы и ссылки внутри папок пропускаются (файл, названный явно, берётся всегда).
    /// Повторы убираются. Несуществующие пути возвращаются отдельно.
    /// </summary>
    public static (IReadOnlyList<string> Files, IReadOnlyList<string> Missing) Expand(
        IEnumerable<string> paths, CancellationToken ct = default)
    {
        var result = ExpandWithReport(paths, LegacyOptions, ct);
        return (result.Files, result.Missing);
    }

    /// <summary>
    /// Раскрывает список в файлы по настройкам. Каждая папка оценивается по своему верхнему уровню:
    /// если она похожа на программу, игру или проект, пропускается целиком (внутрь не заходим) и попадает в SkippedFolders.
    /// Если вложенные папки выключены, берутся только файлы верхнего уровня.
    /// Файл, названный явно, берётся всегда.
    /// </summary>
    public static ExpandResult ExpandWithReport(
        IEnumerable<string> paths, ImportOptions options, CancellationToken ct = default)
    {
        var files = new List<string>();
        var missing = new List<string>();
        var skipped = new List<SkippedFolder>();
        var groups = new List<(string Folder, string Reason, List<string> Files)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int ignored = 0, notEntered = 0;

        // Видим и скрытые записи: служебная папка .git помечена скрытой, но по ней узнаётся проект
        var enumeration = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        const FileAttributes Ignored = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

        foreach (var raw in paths)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(raw);

            if (File.Exists(path))
            {
                if (seen.Add(path)) files.Add(path);
                continue;
            }

            if (!Directory.Exists(path))
            {
                missing.Add(path);
                continue;
            }

            // Group: номер подозрительной папки, внутри которой мы сейчас находимся (-1: ни в какой)
            var pending = new Stack<(string Dir, bool IsRoot, int Group)>();
            pending.Push((path, true, -1));

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (dir, isRoot, group) = pending.Pop();

                var fileEntries = new List<FileInfo>();
                var folderEntries = new List<DirectoryInfo>();
                try
                {
                    foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", enumeration))
                    {
                        if (entry is DirectoryInfo d) folderEntries.Add(d);
                        else if (entry is FileInfo f) fileEntries.Add(f);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped.Add(new SkippedFolder(dir, "нет доступа к папке"));
                    continue;
                }

                if (options.SkipProgramFolders)
                {
                    var verdict = ProgramFolderDetector.Evaluate(
                        fileEntries.Select(f => f.Name).ToList(),
                        folderEntries.Select(d => d.Name).ToList(),
                        isRoot);

                    if (verdict.IsProgram)
                    {
                        skipped.Add(new SkippedFolder(dir, verdict.Reason));
                        continue;
                    }

                    // Слабое подозрение (только вложенные папки): пользователь решит, что с ними делать
                    if (group < 0 && !isRoot)
                    {
                        var suspicion = ProgramFolderDetector.Suspicion(fileEntries.Select(f => f.Name).ToList());
                        if (suspicion is not null)
                        {
                            groups.Add((dir, suspicion, new List<string>()));
                            group = groups.Count - 1;
                        }
                    }
                }

                foreach (var file in fileEntries.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if ((file.Attributes & Ignored) != 0)
                    {
                        ignored++;
                        continue;
                    }

                    if (seen.Add(file.FullName))
                    {
                        files.Add(file.FullName);
                        if (group >= 0) groups[group].Files.Add(file.FullName);
                    }
                }

                var enterable = new List<DirectoryInfo>();
                foreach (var folder in folderEntries)
                {
                    if ((folder.Attributes & Ignored) != 0) ignored++;
                    else enterable.Add(folder);
                }

                if (!options.IncludeSubfolders)
                {
                    notEntered += enterable.Count;
                    continue;
                }

                // В обратном порядке, чтобы папки обрабатывались по алфавиту
                foreach (var folder in enterable.OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase))
                    pending.Push((folder.FullName, false, group));
            }
        }

        var notes = new List<string>();
        if (notEntered > 0)
            notes.Add($"Вложенных папок не тронуто: {notEntered} (включите «Заходить во вложенные папки», чтобы импортировать и их)");
        if (ignored > 0)
            notes.Add($"Скрытых, системных элементов и ссылок пропущено: {ignored}");

        return new ExpandResult(files, missing, skipped)
        {
            SuspiciousFolders = groups.Select(g => new SuspiciousFolder(g.Folder, g.Reason, g.Files)).ToList(),
            Notes = notes
        };
    }

    /// <summary>
    /// Шаг 1: раскрывает список и находит файлы, которые уже есть в библиотеке (по хешу).
    /// Прогресс: «обработано Done из Total» по файлам.
    /// </summary>
    public async Task<BatchPlan> AnalyzeAsync(
        IEnumerable<string> paths, IProgress<BatchProgress>? progress = null, CancellationToken ct = default,
        ImportOptions? options = null)
    {
        var duplicates = new Dictionary<string, DuplicateOf>(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> files;
        IReadOnlyList<string> missing;
        IReadOnlyList<SkippedFolder> skipped;
        IReadOnlyList<SuspiciousFolder> suspicious;
        IReadOnlyList<string> notes;
        try
        {
            // options = null: как раньше, заходить во все папки и ничего не пропускать по признакам программ
            var expanded = ExpandWithReport(paths, options ?? LegacyOptions, ct);
            files = expanded.Files;
            missing = expanded.Missing;
            skipped = expanded.SkippedFolders;
            suspicious = expanded.SuspiciousFolders;
            notes = expanded.Notes;
        }
        catch (OperationCanceledException)
        {
            return new BatchPlan(Array.Empty<string>(), Array.Empty<string>(), duplicates, WasCancelled: true);
        }

        if (_duplicates is null)
            return new BatchPlan(files, missing, duplicates, WasCancelled: false) { SkippedFolders = skipped, SuspiciousFolders = suspicious, Notes = notes };

        for (var i = 0; i < files.Count; i++)
        {
            if (ct.IsCancellationRequested)
                return new BatchPlan(files, missing, duplicates, WasCancelled: true) { SkippedFolders = skipped, SuspiciousFolders = suspicious, Notes = notes };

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
                return new BatchPlan(files, missing, duplicates, WasCancelled: true) { SkippedFolders = skipped, SuspiciousFolders = suspicious, Notes = notes };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Файл не прочитать (занят, нет доступа): не дубликат; при импорте об этом сообщит обычная ошибка
            }
        }

        return new BatchPlan(files, missing, duplicates, WasCancelled: false) { SkippedFolders = skipped, SuspiciousFolders = suspicious, Notes = notes };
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
            skipDuplicates: duplicates == DuplicateHandling.Skip, deleteOriginal, progress, ct, plan.SkippedFolders, plan.Notes);

    private async Task<BatchResult> RunAsync(
        IReadOnlyList<string> files, IReadOnlyList<string> missing,
        IReadOnlyDictionary<string, DuplicateOf>? knownDuplicates, bool skipDuplicates,
        bool deleteOriginal, IProgress<BatchProgress>? progress, CancellationToken ct,
        IReadOnlyList<SkippedFolder>? skippedFolders = null, IReadOnlyList<string>? notes = null)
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

        return new BatchResult(batchId, items, total, cancelled)
        {
            SkippedFolders = skippedFolders ?? Array.Empty<SkippedFolder>(),
            Notes = notes ?? Array.Empty<string>()
        };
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