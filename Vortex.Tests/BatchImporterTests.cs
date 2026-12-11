using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Journal;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class BatchImporterTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-batch-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly BatchImporter _batch;

    public BatchImporterTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(_srcDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _batch = new BatchImporter(_service, _lib);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private string MakeFile(string relPath, int size = 2000, int seed = 1)
    {
        var path = Path.Combine(_srcDir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private long Count(string sql)
    {
        using var c = _db.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private string[] AllLibraryFiles() => Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories);
    private string[] AllLibraryFolders() => Directory.GetDirectories(_lib.LibraryDir, "*", SearchOption.AllDirectories);

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _action;
        public SyncProgress(Action<T> action) => _action = action;
        public void Report(T value) => _action(value);
    }

    // ---------- раскрытие списка ----------

    [Fact]
    public void Expand_WalksFoldersRecursively_AndRemovesDuplicates()
    {
        var a = MakeFile(Path.Combine("docs", "1.txt"), seed: 1);
        MakeFile(Path.Combine("docs", "deep", "2.txt"), seed: 2);
        var c = MakeFile("3.txt", seed: 3);

        var (files, missing) = BatchImporter.Expand(new[] { Path.Combine(_srcDir, "docs"), a, c, c });

        Assert.Equal(3, files.Count);
        Assert.Empty(missing);
    }

    [Fact]
    public void Expand_ReportsMissingPaths()
    {
        var (files, missing) = BatchImporter.Expand(new[] { Path.Combine(_srcDir, "нет-такого.txt") });

        Assert.Empty(files);
        Assert.Single(missing);
    }

    [Fact]
    public void Expand_SkipsHiddenFilesInFolders_ButTakesExplicitHiddenFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        MakeFile(Path.Combine("folder", "visible.txt"), seed: 1);
        var hidden = MakeFile(Path.Combine("folder", "Thumbs.db"), seed: 2);
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var (fromFolder, _) = BatchImporter.Expand(new[] { Path.Combine(_srcDir, "folder") });
        var (explicitFile, _) = BatchImporter.Expand(new[] { hidden });

        Assert.Single(fromFolder);
        Assert.Single(explicitFile);
    }

    // ---------- импорт ----------

    [Fact]
    public async Task Import_100Files_AllImported_UnderOneBatch_WithProgress()
    {
        for (var i = 0; i < 100; i++)
            MakeFile(Path.Combine($"folder{i % 10}", $"file{i}.{(i % 2 == 0 ? "jpg" : "pdf")}"), size: 5000, seed: i);

        BatchProgress? last = null;
        var count = 0;
        var progress = new SyncProgress<BatchProgress>(p => { last = p; count++; });

        var result = await _batch.ImportAsync(new[] { _srcDir }, progress: progress);

        Assert.Equal(100, result.ImportedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.False(result.WasCancelled);
        Assert.Equal(100, AllLibraryFiles().Length);
        Assert.Equal(100, Count("SELECT COUNT(*) FROM files"));
        Assert.Equal(100, _service.Journal.GetBatch(result.BatchId).Count(o => o.Status == OperationStatus.Completed));

        Assert.NotNull(last);
        Assert.Equal(100, last!.Done);
        Assert.Equal(100, last.Total);
        Assert.True(count >= 100);
    }

    [Fact]
    public async Task Import_OneBadPath_DoesNotStopTheRest()
    {
        var good1 = MakeFile("a.txt", seed: 1);
        var good2 = MakeFile("b.txt", seed: 2);
        var missing = Path.Combine(_srcDir, "нет-такого.txt");

        var result = await _batch.ImportAsync(new[] { good1, missing, good2 });

        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Contains("Импортировано: 2", result.Summary());
        Assert.Contains("с ошибкой: 1", result.Summary());
    }

    [Fact]
    public async Task Import_LockedFile_FailsAloneAndOthersContinue()
    {
        if (!OperatingSystem.IsWindows()) return;

        var good = MakeFile("a.txt", seed: 1);
        var locked = MakeFile("locked.txt", seed: 2);
        using var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await _batch.ImportAsync(new[] { locked, good });

        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Empty(_service.Journal.GetStarted());
    }

    [Fact]
    public async Task Import_FileAlreadyInLibrary_IsSkipped_NotAnError()
    {
        var inside = Path.Combine(_lib.LibraryDir, "x.txt");
        File.WriteAllText(inside, "x");

        var result = await _batch.ImportAsync(new[] { inside });

        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM operations"));
    }

    [Fact]
    public async Task Import_WithDeleteOriginal_RemovesOriginalsOfTheBatch()
    {
        var a = MakeFile("a.txt", seed: 1);
        var b = MakeFile("b.txt", seed: 2);

        var result = await _batch.ImportAsync(new[] { a, b }, deleteOriginal: true);

        Assert.Equal(2, result.OriginalsDeletedCount);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        Assert.Contains("оригиналов удалено: 2", result.Summary());
    }

    [Fact]
    public async Task Import_EmptyInput_IsNotAnError()
    {
        var result = await _batch.ImportAsync(Array.Empty<string>());

        Assert.Equal(0, result.Total);
        Assert.False(result.WasCancelled);
        Assert.Equal("Нет файлов для импорта", result.Summary());
    }

    // ---------- отмена ----------

    [Fact]
    public async Task Cancel_InTheMiddle_StopsCleanly_AndBatchCanBeUndone()
    {
        for (var i = 0; i < 30; i++)
            MakeFile($"file{i:D2}.txt", seed: i);

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<BatchProgress>(p =>
        {
            // Отменяем посреди копирования шестого файла
            if (p.Imported >= 5 && p.CurrentFileFraction > 0) cts.Cancel();
        });

        var result = await _batch.ImportAsync(new[] { _srcDir }, progress: progress, ct: cts.Token);

        Assert.True(result.WasCancelled);
        Assert.Equal(5, result.ImportedCount);
        Assert.Equal(5, Count("SELECT COUNT(*) FROM files"));
        Assert.Empty(_service.Journal.GetStarted());                                   // ни одной «зависшей» операции
        var tmpDir = Path.Combine(_lib.ServiceDir, "tmp");
        Assert.Empty(Directory.Exists(tmpDir) ? Directory.GetFiles(tmpDir) : Array.Empty<string>());
        Assert.Contains("отменено", result.Summary());

        // «Отменить импорт» откатывает всё, что успело импортироваться
        var undone = await _service.UndoBatchAsync(result.BatchId);

        Assert.Equal(5, undone.Count);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
        Assert.Empty(AllLibraryFiles());
        Assert.Empty(AllLibraryFolders());
    }

    [Fact]
    public async Task Cancel_BeforeStart_ReturnsCancelledResult()
    {
        MakeFile("a.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await _batch.ImportAsync(new[] { _srcDir }, ct: cts.Token);

        Assert.True(result.WasCancelled);
        Assert.Equal(0, result.ImportedCount);
        Assert.Empty(AllLibraryFiles());
    }

    // ---------- тексты итога ----------

    [Fact]
    public void DetailLines_AreLimited()
    {
        var items = Enumerable.Range(0, 8)
            .Select(i => new BatchItemResult($"C:\\x\\f{i}.txt", BatchItemStatus.Failed, "ошибка"))
            .ToList();
        var result = new BatchResult("id", items, 8, false);

        var lines = result.DetailLines(5);

        Assert.Equal(6, lines.Count);
        Assert.Equal("…и ещё 3", lines[^1]);
        Assert.StartsWith("f0.txt: ошибка", lines[0]);
    }
}