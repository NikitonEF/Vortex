using Vortex.Core.Journal;
using Vortex.Core.Library;
using Vortex.Core.Tags;
using Vortex.Data;

namespace Vortex.Core.Import;

public enum UndoOutcome
{
    Deleted,       // копия удалена (оригинал на месте, копия не менялась)
    MovedToTrash,  // копию нельзя удалять безопасно: она изменена или оригинала уже нет
    AlreadyGone    // копии в библиотеке уже нет, почищена только база
}

public sealed record ImportResult(
    long OperationId,
    long FileId,
    ImportedFile Imported,
    bool OriginalDeleted = false,
    long? DeleteOperationId = null,
    string? DeleteNote = null);

public sealed record UndoResult(
    long OperationId,
    UndoOutcome Outcome,
    string? TrashPath,
    string? RestoredOriginalPath = null);

/// <summary>Импорт файла с журналом, безопасным удалением оригинала и отменой.</summary>
public sealed class ImportService
{
    private readonly LibraryPaths _library;
    private readonly FileImporter _importer;

    public ImportService(VortexDatabase db, LibraryPaths library, FileImporter? importer = null)
    {
        _library = library;
        _importer = importer ?? new FileImporter();
        Journal = new OperationJournal(db);
    }

    public OperationJournal Journal { get; }

    /// <summary>Только для тестов: вызывается перед проверкой оригинала к удалению.</summary>
    public Action<string>? BeforeDeleteOriginalHook { get; init; }

    private sealed record OriginalDeletion(bool Deleted, long OperationId, string? Note);

    public async Task<ImportResult> ImportAsync(
        string sourcePath, string? batchId = null, bool deleteOriginal = false,
        IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var source = Path.GetFullPath(sourcePath);
        var opId = Journal.Begin(OperationKind.Import, source, batchId);

        ImportedFile imported;
        try
        {
            var subfolder = LibraryLayout.SubfolderFor(
                Path.GetFileName(source), File.GetLastWriteTimeUtc(source), DateTime.UtcNow);
            imported = await _importer.CopyVerifiedAsync(source, _library, progress, ct, subfolder);
        }
        catch (Exception ex)
        {
            SafeMarkFailed(opId, ex is OperationCanceledException ? "Отменено" : ex.Message);
            throw;
        }

        long fileId;
        try
        {
            var tags = SystemTagger.GetTagNames(
                Path.GetFileName(imported.FullPath), imported.SizeBytes, File.GetLastWriteTimeUtc(imported.FullPath));
            fileId = Journal.CompleteImport(opId, imported, tags);
        }
        catch (Exception ex)
        {
            // В базу записать не удалось: убираем копию, чтобы в библиотеке не осталось файла без записи.
            // Оригинал на этом этапе не тронут.
            TryDelete(imported.FullPath);
            SafeMarkFailed(opId, "Не удалось записать в базу: " + ex.Message);
            throw;
        }

        var result = new ImportResult(opId, fileId, imported);
        if (!deleteOriginal) return result;

        var deletion = await DeleteOriginalAsync(imported, source, opId, batchId, ct);
        return result with
        {
            OriginalDeleted = deletion.Deleted,
            DeleteOperationId = deletion.OperationId,
            DeleteNote = deletion.Note
        };
    }

    /// <summary>
    /// Удаляет оригинал, только если копия на месте, а сам оригинал не изменился после копирования.
    /// Любая неудача оставляет оригинал на месте и записывается в журнал; импорт при этом остаётся успешным.
    /// </summary>
    private async Task<OriginalDeletion> DeleteOriginalAsync(
        ImportedFile imported, string source, long importOpId, string? batchId, CancellationToken ct)
    {
        var delId = Journal.Begin(OperationKind.DeleteOriginal, source, batchId,
            parentId: importOpId, relPath: imported.RelativePath, contentHash: imported.Sha256);

        OriginalDeletion Skip(string note)
        {
            SafeMarkFailed(delId, note);
            return new OriginalDeletion(false, delId, note);
        }

        try
        {
            if (!File.Exists(imported.FullPath) || new FileInfo(imported.FullPath).Length != imported.SizeBytes)
                return Skip("Копия в библиотеке не найдена или не совпадает по размеру, оригинал оставлен");

            BeforeDeleteOriginalHook?.Invoke(source);

            if (!File.Exists(source))
                return Skip("Оригинала уже нет на месте");

            var currentHash = await FileHasher.ComputeSha256Async(source, null, ct);
            if (!string.Equals(currentHash, imported.Sha256, StringComparison.Ordinal))
                return Skip("Оригинал изменился после копирования, оставлен на месте");

            File.Delete(source);
            if (File.Exists(source))
                return Skip("Не удалось удалить оригинал");

            Journal.SetStatus(delId, OperationStatus.Started, OperationStatus.Completed,
                "Оригинал удалён после проверки копии");
            return new OriginalDeletion(true, delId, null);
        }
        catch (OperationCanceledException)
        {
            return Skip("Отменено, оригинал оставлен");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Skip("Оригинал не удалён (занят или только для чтения): " + ex.Message);
        }
    }

    /// <summary>
    /// Отменяет завершённый импорт: копия, запись в базе, связи с тегами.
    /// Если оригинал был удалён, сначала возвращает его из копии (с проверкой хеша).
    /// </summary>
    public async Task<UndoResult> UndoAsync(long operationId, CancellationToken ct = default)
    {
        var op = Journal.Get(operationId)
                 ?? throw new InvalidOperationException($"Операция {operationId} не найдена.");

        if (op.Kind != OperationKind.Import || op.Status != OperationStatus.Completed || op.RelPath is null)
            throw new InvalidOperationException(
                $"Операцию {operationId} нельзя отменить (тип «{op.Kind}», статус «{op.Status}»).");

        string? restored = null;
        var deletion = Journal.GetChildren(op.Id).FirstOrDefault(c =>
            c.Kind == OperationKind.DeleteOriginal && c.Status == OperationStatus.Completed);
        if (deletion is not null)
            restored = await RestoreOriginalAsync(op, deletion, ct);

        var copyPath = Path.Combine(_library.LibraryDir, op.RelPath);
        UndoOutcome outcome;
        string? trashPath = null;

        // Сначала файл, потом база: если сбой случится между ними, повторная отмена доведёт дело до конца
        if (!File.Exists(copyPath))
        {
            outcome = UndoOutcome.AlreadyGone;
            RemoveEmptyFolders(copyPath);
        }
        else
        {
            var hash = await FileHasher.ComputeSha256Async(copyPath, null, ct);
            var copyUntouched = string.Equals(hash, op.ContentHash, StringComparison.Ordinal);
            var originalStillThere = op.SourcePath is not null && File.Exists(op.SourcePath);

            if (copyUntouched && originalStillThere)
            {
                File.Delete(copyPath);
                RemoveEmptyFolders(copyPath);
                outcome = UndoOutcome.Deleted;
            }
            else
            {
                trashPath = MoveToTrash(copyPath, op.Id);
                RemoveEmptyFolders(copyPath);
                outcome = UndoOutcome.MovedToTrash;
            }
        }

        Journal.MarkUndone(op.Id, outcome switch
        {
            UndoOutcome.Deleted => "Копия удалена",
            UndoOutcome.MovedToTrash => "Копия перенесена в корзину Vortex: изменена после импорта или оригинала нет",
            _ => "Копии в библиотеке уже не было"
        });

        return new UndoResult(op.Id, outcome, trashPath, restored);
    }

    /// <summary>
    /// Возвращает удалённый оригинал из копии в библиотеке. При любой неопределённости отказывает:
    /// лучше остановить отмену, чем потерять единственную копию.
    /// </summary>
    private async Task<string> RestoreOriginalAsync(OperationRecord importOp, OperationRecord deletion, CancellationToken ct)
    {
        var copyPath = Path.Combine(_library.LibraryDir, importOp.RelPath!);
        if (!File.Exists(copyPath))
            throw new InvalidOperationException(
                "Оригинал был удалён при импорте, а копии в библиотеке уже нет: восстанавливать нечего. " +
                "Отмена остановлена, чтобы ничего не потерять.");

        var copyHash = await FileHasher.ComputeSha256Async(copyPath, null, ct);
        if (!string.Equals(copyHash, importOp.ContentHash, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Копия в библиотеке изменена после импорта, а оригинал удалён. " +
                "Отмена остановлена, чтобы ничего не потерять: разберитесь с файлом вручную.");

        var target = deletion.SourcePath
                     ?? throw new InvalidOperationException("В журнале нет пути удалённого оригинала.");

        if (File.Exists(target))
        {
            var existingHash = await FileHasher.ComputeSha256Async(target, null, ct);
            if (!string.Equals(existingHash, importOp.ContentHash, StringComparison.Ordinal))
                target = UniqueRestorePath(target); // на этом месте уже лежит другой файл: не перезаписываем
        }

        if (!File.Exists(target))
            await _importer.CopyVerifiedToAsync(copyPath, target, null, ct);

        Journal.SetStatus(deletion.Id, OperationStatus.Completed, OperationStatus.Undone,
            $"Оригинал восстановлен: {target}");
        return target;
    }

    /// <summary>Отменяет весь пакетный импорт: завершённые операции пакета, начиная с последней.</summary>
    public async Task<IReadOnlyList<UndoResult>> UndoBatchAsync(string batchId, CancellationToken ct = default)
    {
        var results = new List<UndoResult>();
        var ops = Journal.GetBatch(batchId)
            .Where(o => o.Kind == OperationKind.Import && o.Status == OperationStatus.Completed)
            .OrderByDescending(o => o.Id);

        foreach (var op in ops)
            results.Add(await UndoAsync(op.Id, ct));

        return results;
    }

    /// <summary>
    /// Вызывать при запуске приложения, до начала новых импортов:
    /// чистит недокопированные файлы и закрывает прерванные операции. Возвращает число прерванных.
    /// </summary>
    public int RecoverInterrupted()
    {
        var tmpDir = Path.Combine(_library.ServiceDir, "tmp");
        if (Directory.Exists(tmpDir))
        {
            foreach (var file in Directory.GetFiles(tmpDir))
                TryDelete(file);
        }

        // Сбой мог случиться уже после удаления оригинала, но до записи об этом в журнал.
        // Если оригинала нет, удаление состоялось: фиксируем, чтобы отмена могла его вернуть.
        foreach (var op in Journal.GetStarted().Where(o => o.Kind == OperationKind.DeleteOriginal))
        {
            if (op.SourcePath is not null && !File.Exists(op.SourcePath))
                Journal.SetStatus(op.Id, OperationStatus.Started, OperationStatus.Completed,
                    "Завершено при восстановлении после сбоя: оригинала уже нет");
        }

        return Journal.FailInterrupted();
    }

    /// <summary>
    /// После удаления файла убирает опустевшие папки вверх по дереву, но только внутри Library
    /// и никогда сам Library. Папка, в которой остались другие файлы, не трогается.
    /// </summary>
    private void RemoveEmptyFolders(string filePath)
    {
        var libraryDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_library.LibraryDir));
        var prefix = libraryDir + Path.DirectorySeparatorChar;
        var dir = Path.GetDirectoryName(filePath);

        while (!string.IsNullOrEmpty(dir) && dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any()) return;
                Directory.Delete(dir);
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }

            dir = Path.GetDirectoryName(dir);
        }
    }

    private string MoveToTrash(string path, long operationId)
    {
        var dir = Path.Combine(_library.TrashDir, $"op-{operationId}");
        Directory.CreateDirectory(dir);

        var name = Path.GetFileName(path);
        var target = Path.Combine(dir, name);
        for (var i = 2; File.Exists(target); i++)
            target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");

        File.Move(path, target);
        return target;
    }

    /// <summary>a.txt, затем a (восстановлено).txt, a (восстановлено 2).txt …</summary>
    private static string UniqueRestorePath(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        var candidate = Path.Combine(dir, $"{stem} (восстановлено){ext}");
        for (var i = 2; File.Exists(candidate); i++)
            candidate = Path.Combine(dir, $"{stem} (восстановлено {i}){ext}");
        return candidate;
    }

    private void SafeMarkFailed(long opId, string note)
    {
        try { Journal.MarkFailed(opId, note); }
        catch { /* журнал не должен скрывать исходную ошибку */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}