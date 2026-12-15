using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class IntegrityTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-int-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly IntegrityChecker _checker;

    public IntegrityTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(_srcDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _checker = new IntegrityChecker(_db, _lib);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private async Task<ImportResult> ImportAsync(string name, string content = "hello")
    {
        var path = Path.Combine(_srcDir, name);
        File.WriteAllText(path, content);
        return await _service.ImportAsync(path);
    }

    private sealed class SyncProgress : IProgress<(int Done, int Total)>
    {
        private readonly Action<(int Done, int Total)> _action;
        public SyncProgress(Action<(int Done, int Total)> action) => _action = action;
        public void Report((int Done, int Total) value) => _action(value);
    }

    [Fact]
    public async Task CleanLibrary_HasNoIssues()
    {
        await ImportAsync("a.jpg", "photo");
        await ImportAsync("b.pdf", "document");

        var report = await _checker.CheckAsync();

        Assert.True(report.IsClean);
        Assert.Equal(2, report.FilesInDatabase);
        Assert.Equal(2, report.FilesOnDisk);
        Assert.Contains("Расхождений нет", report.Summary());
    }

    [Fact]
    public async Task EmptyLibrary_IsClean()
    {
        var report = await _checker.CheckAsync();

        Assert.True(report.IsClean);
        Assert.Equal(0, report.FilesInDatabase);
        Assert.Equal(0, report.FilesOnDisk);
    }

    [Fact]
    public async Task ManuallyDeletedFile_IsFound()
    {
        var kept = await ImportAsync("kept.txt", "keep");
        var removed = await ImportAsync("removed.txt", "remove");
        File.Delete(removed.Imported.FullPath);

        var report = await _checker.CheckAsync();

        var issue = Assert.Single(report.Issues);
        Assert.Equal(IntegrityIssueKind.MissingFile, issue.Kind);
        Assert.Equal(removed.FileId, issue.FileId);
        Assert.Equal(removed.Imported.RelativePath, issue.RelPath);
        Assert.Contains("записей без файла: 1", report.Summary());
        Assert.True(File.Exists(kept.Imported.FullPath));      // ничего не тронуто
    }

    [Fact]
    public async Task ManuallyAddedFile_IsFound()
    {
        await ImportAsync("a.txt");
        var stray = Path.Combine(_lib.LibraryDir, "Документы", "2026-12", "посторонний.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        File.WriteAllText(stray, "я сюда попал мимо Vortex");

        var report = await _checker.CheckAsync();

        var issue = Assert.Single(report.Issues);
        Assert.Equal(IntegrityIssueKind.UntrackedFile, issue.Kind);
        Assert.Null(issue.FileId);
        Assert.Equal(Path.Combine("Документы", "2026-12", "посторонний.txt"), issue.RelPath);
        Assert.Contains("файлов без записи: 1", report.Summary());
        Assert.True(File.Exists(stray));                        // отчёт ничего не удаляет
    }

    [Fact]
    public async Task ChangedSize_IsFound()
    {
        var r = await ImportAsync("a.txt", "short");
        File.AppendAllText(r.Imported.FullPath, " and much longer now");

        var report = await _checker.CheckAsync();

        var issue = Assert.Single(report.Issues);
        Assert.Equal(IntegrityIssueKind.SizeMismatch, issue.Kind);
        Assert.Contains("a.txt", issue.Message);
    }

    [Fact]
    public async Task SameSizeButChangedContent_IsOnlyFoundWhenVerifyingContent()
    {
        var r = await ImportAsync("a.txt", "0123456789");
        File.WriteAllText(r.Imported.FullPath, "ABCDEFGHIJ");   // та же длина, другое содержимое

        var quick = await _checker.CheckAsync();
        var thorough = await _checker.CheckAsync(verifyHashes: true);

        Assert.True(quick.IsClean);
        Assert.False(quick.HashesVerified);
        var issue = Assert.Single(thorough.Issues);
        Assert.Equal(IntegrityIssueKind.HashMismatch, issue.Kind);
        Assert.True(thorough.HashesVerified);
    }

    [Fact]
    public async Task VerifyingContent_OnACleanLibrary_FindsNothing_AndReportsProgress()
    {
        for (var i = 0; i < 3; i++) await ImportAsync($"f{i}.txt", $"content {i}");

        var last = (Done: -1, Total: -1);
        var calls = 0;
        var report = await _checker.CheckAsync(true, new SyncProgress(p => { last = p; calls++; }));

        Assert.True(report.IsClean);
        Assert.True(report.HashesVerified);
        Assert.Contains("содержимое проверено", report.Summary());
        Assert.Equal((3, 3), last);
        Assert.True(calls >= 3);
    }

    [Fact]
    public async Task Cancelling_ReturnsAPartialReport_WithoutThrowing()
    {
        await ImportAsync("a.txt", "one");
        await ImportAsync("b.txt", "two");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var report = await _checker.CheckAsync(true, ct: cts.Token);

        Assert.True(report.WasCancelled);
        Assert.False(report.IsClean);
        Assert.Contains("отменена", report.Summary());
    }

    [Fact]
    public async Task AfterUndo_LibraryIsStillConsistent()
    {
        var r = await ImportAsync("a.jpg", "photo");
        await _service.UndoAsync(r.OperationId);

        var report = await _checker.CheckAsync(true);

        Assert.True(report.IsClean);
        Assert.Equal(0, report.FilesInDatabase);
    }

    [Fact]
    public async Task FilesInSubfolders_WithCyrillicNames_AreMatchedCorrectly()
    {
        await ImportAsync("лекция.pdf", "текст лекции");
        await ImportAsync("фото.jpg", "картинка");

        var report = await _checker.CheckAsync(true);

        Assert.True(report.IsClean);
        Assert.Equal(2, report.FilesOnDisk);
    }

    [Fact]
    public async Task HiddenAndSystemFilesInLibrary_AreIgnored()
    {
        if (!OperatingSystem.IsWindows()) return;

        await ImportAsync("a.txt");
        var hidden = Path.Combine(_lib.LibraryDir, "desktop.ini");
        File.WriteAllText(hidden, "[.ShellClassInfo]");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);

        var report = await _checker.CheckAsync();

        Assert.True(report.IsClean);
    }

    [Fact]
    public async Task StaleTemporaryFiles_AreCounted()
    {
        await ImportAsync("a.txt");
        var tmpDir = Path.Combine(_lib.ServiceDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        File.WriteAllText(Path.Combine(tmpDir, "left-over.part"), "обрывок");

        var report = await _checker.CheckAsync();

        Assert.Equal(1, report.StaleTemporaryFiles);
        Assert.Contains("временных файлов: 1", report.Summary());
    }

    [Fact]
    public async Task SeveralKindsAtOnce_AreAllReported_InAStableOrder()
    {
        var gone = await ImportAsync("gone.txt", "gone");
        var grown = await ImportAsync("grown.txt", "small");
        File.Delete(gone.Imported.FullPath);
        File.AppendAllText(grown.Imported.FullPath, "!!!");
        File.WriteAllText(Path.Combine(_lib.LibraryDir, "stray1.txt"), "x");
        File.WriteAllText(Path.Combine(_lib.LibraryDir, "stray2.txt"), "y");

        var report = await _checker.CheckAsync();

        Assert.Equal(2, report.Count(IntegrityIssueKind.UntrackedFile));
        Assert.Equal(1, report.Count(IntegrityIssueKind.MissingFile));
        Assert.Equal(1, report.Count(IntegrityIssueKind.SizeMismatch));
        var summary = report.Summary();
        Assert.Contains("файлов без записи: 2", summary);
        Assert.Contains("записей без файла: 1", summary);
        Assert.Contains("другой размер: 1", summary);
        Assert.Equal(IntegrityIssueKind.MissingFile, report.Issues[0].Kind);   // порядок: сначала «запись без файла»
    }

    [Fact]
    public void Lines_AreLimited()
    {
        var issues = Enumerable.Range(0, 12)
            .Select(i => new IntegrityIssue(IntegrityIssueKind.UntrackedFile, $"f{i}.txt", null, $"Файл без записи в базе: f{i}.txt"))
            .ToList();
        var report = new IntegrityReport(0, 12, issues, false, false, 0);

        var lines = report.Lines(8);

        Assert.Equal(9, lines.Count);
        Assert.Equal("…и ещё 4", lines[^1]);
    }
}