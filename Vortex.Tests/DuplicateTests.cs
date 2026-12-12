using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class DuplicateTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-dup-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly string _dropDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly DuplicateFinder _finder;
    private readonly BatchImporter _batch;

    public DuplicateTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        _dropDir = Path.Combine(_tmp, "drop");
        Directory.CreateDirectory(_srcDir);
        Directory.CreateDirectory(_dropDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _finder = new DuplicateFinder(_db, _lib);
        _batch = new BatchImporter(_service, _lib, _finder);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private static string Make(string dir, string name, int seed, int size = 3000)
    {
        var path = Path.Combine(dir, name);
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

    // ---------- DuplicateFinder ----------

    [Fact]
    public async Task SameContent_DifferentName_IsDuplicate()
    {
        var original = Make(_srcDir, "a.txt", seed: 1);
        var imported = await _service.ImportAsync(original);
        var copy = Make(_dropDir, "completely-other-name.txt", seed: 1);

        var dup = await _finder.FindAsync(copy);

        Assert.NotNull(dup);
        Assert.Equal(imported.FileId, dup!.FileId);
        Assert.Equal("a.txt", dup.Name);
    }

    [Fact]
    public async Task SameSize_DifferentContent_IsNotDuplicate()
    {
        await _service.ImportAsync(Make(_srcDir, "a.txt", seed: 1));
        var other = Make(_dropDir, "b.txt", seed: 2); // тот же размер, другое содержимое

        Assert.Null(await _finder.FindAsync(other));
    }

    [Fact]
    public async Task EmptyFiles_AreNeverDuplicates()
    {
        var empty1 = Make(_srcDir, "empty1.txt", seed: 1, size: 0);
        var empty2 = Make(_dropDir, "empty2.txt", seed: 1, size: 0);
        await _service.ImportAsync(empty1);

        Assert.Null(await _finder.FindAsync(empty2));
    }

    [Fact]
    public async Task StoredCopyMissingOnDisk_IsNotDuplicate()
    {
        var r = await _service.ImportAsync(Make(_srcDir, "a.txt", seed: 1));
        File.Delete(r.Imported.FullPath); // копию из библиотеки удалили руками
        var copy = Make(_dropDir, "a-again.txt", seed: 1);

        Assert.Null(await _finder.FindAsync(copy));
    }

    [Fact]
    public async Task AfterUndo_FileIsNoLongerADuplicate()
    {
        var r = await _service.ImportAsync(Make(_srcDir, "a.txt", seed: 1));
        await _service.UndoAsync(r.OperationId);
        var copy = Make(_dropDir, "a-again.txt", seed: 1);

        Assert.Null(await _finder.FindAsync(copy));
    }

    [Fact]
    public void SizeIndex_Exists()
        => Assert.Equal(1, Count("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_files_size'"));

    // ---------- BatchImporter: анализ и политика ----------

    [Fact]
    public async Task SameFileTwice_SecondTimeIsFoundAsDuplicate()
    {
        // Условие «Готово» из спецификации: один и тот же файл дважды
        var file = Make(_srcDir, "photo.jpg", seed: 1);
        var first = await _batch.ImportAsync(new[] { file });
        Assert.Equal(1, first.ImportedCount);

        var plan = await _batch.AnalyzeAsync(new[] { file });

        Assert.Single(plan.Duplicates);
        Assert.Equal("photo.jpg", plan.Duplicates[file].Name);
    }

    [Fact]
    public async Task Analyze_FindsEveryDuplicateOfTheLibrary()
    {
        await _batch.ImportAsync(new[] { _srcDir });                       // пусто, ничего не импортирует
        foreach (var seed in new[] { 1, 2, 3 })
            await _service.ImportAsync(Make(_srcDir, $"orig{seed}.bin", seed));

        foreach (var seed in new[] { 1, 2, 3 })
            Make(_dropDir, $"copy{seed}.bin", seed);                       // дубликаты
        Make(_dropDir, "new1.bin", 10);
        Make(_dropDir, "new2.bin", 11);

        var plan = await _batch.AnalyzeAsync(new[] { _dropDir });

        Assert.Equal(5, plan.Files.Count);
        Assert.Equal(3, plan.Duplicates.Count);
        Assert.False(plan.WasCancelled);
    }

    [Fact]
    public async Task Skip_ImportsOnlyNewFiles_AndReportsDuplicates()
    {
        foreach (var seed in new[] { 1, 2, 3 })
            await _service.ImportAsync(Make(_srcDir, $"orig{seed}.bin", seed));
        foreach (var seed in new[] { 1, 2, 3 })
            Make(_dropDir, $"copy{seed}.bin", seed);
        Make(_dropDir, "new1.bin", 10);
        Make(_dropDir, "new2.bin", 11);
        var plan = await _batch.AnalyzeAsync(new[] { _dropDir });

        var result = await _batch.ImportAsync(plan, DuplicateHandling.Skip);

        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(3, result.DuplicateCount);
        Assert.Equal(5, Count("SELECT COUNT(*) FROM files"));          // 3 было + 2 новых
        Assert.Contains("дубликатов пропущено: 3", result.Summary());
        Assert.DoesNotContain(result.DetailLines(), l => l.Contains("Дубликат"));
    }

    [Fact]
    public async Task ImportAnyway_ImportsDuplicatesToo()
    {
        foreach (var seed in new[] { 1, 2, 3 })
            await _service.ImportAsync(Make(_srcDir, $"orig{seed}.bin", seed));
        foreach (var seed in new[] { 1, 2, 3 })
            Make(_dropDir, $"copy{seed}.bin", seed);
        var plan = await _batch.AnalyzeAsync(new[] { _dropDir });

        var result = await _batch.ImportAsync(plan, DuplicateHandling.ImportAnyway);

        Assert.Equal(3, result.ImportedCount);
        Assert.Equal(0, result.DuplicateCount);
        Assert.Equal(6, Count("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public async Task Skip_AlsoCatchesDuplicatesInsideTheSameBatch()
    {
        Make(_dropDir, "x1.bin", seed: 5);
        Make(_dropDir, "x2.bin", seed: 5);   // то же содержимое, в библиотеке ещё нет ни одного
        Make(_dropDir, "y.bin", seed: 6);
        var plan = await _batch.AnalyzeAsync(new[] { _dropDir });
        Assert.Empty(plan.Duplicates);       // относительно библиотеки дубликатов нет

        var result = await _batch.ImportAsync(plan, DuplicateHandling.Skip);

        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(1, result.DuplicateCount);
        Assert.Equal(2, Count("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public async Task Skip_DoesNotDeleteOriginalOfSkippedDuplicate()
    {
        await _service.ImportAsync(Make(_srcDir, "orig.bin", seed: 1));
        var dropped = Make(_dropDir, "copy.bin", seed: 1);
        var plan = await _batch.AnalyzeAsync(new[] { dropped });

        var result = await _batch.ImportAsync(plan, DuplicateHandling.Skip, deleteOriginal: true);

        Assert.Equal(1, result.DuplicateCount);
        Assert.Equal(0, result.OriginalsDeletedCount);
        Assert.True(File.Exists(dropped));
    }

    [Fact]
    public async Task Analyze_Cancelled_ReturnsCancelledPlan()
    {
        Make(_dropDir, "a.bin", seed: 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var plan = await _batch.AnalyzeAsync(new[] { _dropDir }, ct: cts.Token);

        Assert.True(plan.WasCancelled);
    }

    [Fact]
    public async Task Analyze_WithoutFinder_FindsNothing_ButStillExpands()
    {
        await _service.ImportAsync(Make(_srcDir, "orig.bin", seed: 1));
        var copy = Make(_dropDir, "copy.bin", seed: 1);
        var batchWithoutFinder = new BatchImporter(_service, _lib);

        var plan = await batchWithoutFinder.AnalyzeAsync(new[] { copy });

        Assert.Single(plan.Files);
        Assert.Empty(plan.Duplicates);
    }
}