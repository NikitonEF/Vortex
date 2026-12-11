using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Journal;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class DeleteOriginalTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-del-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;

    public DeleteOriginalTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(_srcDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private static byte[] Bytes(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private string MakeFile(string relName, int size = 3000, int seed = 1)
    {
        var path = Path.Combine(_srcDir, relName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Bytes(size, seed));
        return path;
    }

    private long Count(string sql)
    {
        using var c = _db.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void Corrupt(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Seek(10, SeekOrigin.Begin);
        var b = fs.ReadByte();
        fs.Seek(10, SeekOrigin.Begin);
        fs.WriteByte((byte)(b ^ 0xFF));
    }

    private OperationRecord DeleteOp(long importOpId)
        => _service.Journal.GetChildren(importOpId).Single(c => c.Kind == OperationKind.DeleteOriginal);

    // ---------- удаление оригинала ----------

    [Fact]
    public async Task Import_WithoutOption_KeepsOriginal()
    {
        var src = MakeFile("a.txt");

        var r = await _service.ImportAsync(src);

        Assert.False(r.OriginalDeleted);
        Assert.True(File.Exists(src));
        Assert.Empty(_service.Journal.GetChildren(r.OperationId));
    }

    [Fact]
    public async Task Import_WithOption_DeletesOriginalAfterVerification()
    {
        var src = MakeFile("a.txt");
        var bytes = File.ReadAllBytes(src);

        var r = await _service.ImportAsync(src, deleteOriginal: true);

        Assert.True(r.OriginalDeleted);
        Assert.False(File.Exists(src));
        Assert.Equal(bytes, File.ReadAllBytes(r.Imported.FullPath));
        var del = DeleteOp(r.OperationId);
        Assert.Equal(OperationStatus.Completed, del.Status);
        Assert.Equal(r.OperationId, del.ParentId);
        Assert.Equal(src, del.SourcePath);
    }

    [Fact]
    public async Task CorruptedCopy_OriginalStays_AndNothingIsDeleted()
    {
        var service = new ImportService(_db, _lib, new FileImporter { AfterWriteHook = Corrupt });
        var src = MakeFile("a.txt");
        var bytes = File.ReadAllBytes(src);

        await Assert.ThrowsAsync<CopyVerificationException>(
            () => service.ImportAsync(src, deleteOriginal: true));

        Assert.True(File.Exists(src));
        Assert.Equal(bytes, File.ReadAllBytes(src));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM operations WHERE kind = 'delete_original'"));
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OriginalChangedAfterCopy_IsKept_ImportStaysSuccessful()
    {
        var service = new ImportService(_db, _lib)
        {
            BeforeDeleteOriginalHook = p => File.AppendAllText(p, "правка после копирования")
        };
        var src = MakeFile("a.txt");

        var r = await service.ImportAsync(src, deleteOriginal: true);

        Assert.False(r.OriginalDeleted);
        Assert.Contains("изменился", r.DeleteNote);
        Assert.Contains("правка после копирования", File.ReadAllText(src));
        Assert.True(File.Exists(r.Imported.FullPath));
        Assert.Equal(OperationStatus.Completed, service.Journal.Get(r.OperationId)!.Status);
        Assert.Equal(OperationStatus.Failed, DeleteOp(r.OperationId).Status);
    }

    [Fact]
    public async Task ReadOnlyOriginal_IsKept()
    {
        if (!OperatingSystem.IsWindows()) return; // на других ОС read-only не мешает удалению

        var src = MakeFile("ro.txt");
        File.SetAttributes(src, FileAttributes.ReadOnly);
        try
        {
            var r = await _service.ImportAsync(src, deleteOriginal: true);

            Assert.False(r.OriginalDeleted);
            Assert.True(File.Exists(src));
            Assert.True(File.Exists(r.Imported.FullPath));
            Assert.Equal(OperationStatus.Failed, DeleteOp(r.OperationId).Status);
        }
        finally
        {
            File.SetAttributes(src, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task OriginalOpenInAnotherProgram_IsKept()
    {
        if (!OperatingSystem.IsWindows()) return;

        var src = MakeFile("busy.txt");
        using var holder = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read);

        var r = await _service.ImportAsync(src, deleteOriginal: true);

        Assert.False(r.OriginalDeleted);
        Assert.True(File.Exists(src));
        Assert.True(File.Exists(r.Imported.FullPath));
    }

    // ---------- отмена после удаления оригинала ----------

    [Fact]
    public async Task Undo_AfterOriginalDeleted_RestoresOriginalAndRemovesCopy()
    {
        var src = MakeFile("a.txt");
        var bytes = File.ReadAllBytes(src);
        var r = await _service.ImportAsync(src, deleteOriginal: true);

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(UndoOutcome.Deleted, undo.Outcome);
        Assert.Equal(src, undo.RestoredOriginalPath);
        Assert.Equal(bytes, File.ReadAllBytes(src));
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
        Assert.Equal(OperationStatus.Undone, _service.Journal.Get(r.OperationId)!.Status);
        Assert.Equal(OperationStatus.Undone, DeleteOp(r.OperationId).Status);
    }

    [Fact]
    public async Task Undo_AfterOriginalDeleted_CopyMissing_RefusesAndChangesNothing()
    {
        var src = MakeFile("a.txt");
        var r = await _service.ImportAsync(src, deleteOriginal: true);
        File.Delete(r.Imported.FullPath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UndoAsync(r.OperationId));

        Assert.Equal(OperationStatus.Completed, _service.Journal.Get(r.OperationId)!.Status);
        Assert.Equal(OperationStatus.Completed, DeleteOp(r.OperationId).Status);
        Assert.Equal(1, Count("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public async Task Undo_AfterOriginalDeleted_CopyModified_RefusesAndKeepsCopy()
    {
        var src = MakeFile("a.txt");
        var r = await _service.ImportAsync(src, deleteOriginal: true);
        File.AppendAllText(r.Imported.FullPath, "мои правки");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UndoAsync(r.OperationId));

        Assert.True(File.Exists(r.Imported.FullPath));
        Assert.Contains("мои правки", File.ReadAllText(r.Imported.FullPath));
        Assert.False(File.Exists(src));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public async Task Undo_OriginalPathOccupiedByDifferentFile_RestoresUnderAnotherName()
    {
        var src = MakeFile("a.txt", seed: 1);
        var originalBytes = File.ReadAllBytes(src);
        var r = await _service.ImportAsync(src, deleteOriginal: true);
        File.WriteAllBytes(src, Bytes(500, seed: 99)); // на старом месте появился другой файл
        var newcomer = File.ReadAllBytes(src);

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.NotEqual(src, undo.RestoredOriginalPath);
        Assert.Equal(originalBytes, File.ReadAllBytes(undo.RestoredOriginalPath!));
        Assert.Equal(newcomer, File.ReadAllBytes(src)); // чужой файл не тронут
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Undo_OriginalPathAlreadyHasSameContent_DoesNotDuplicate()
    {
        var src = MakeFile("a.txt");
        var bytes = File.ReadAllBytes(src);
        var r = await _service.ImportAsync(src, deleteOriginal: true);
        File.WriteAllBytes(src, bytes); // пользователь сам вернул файл

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(src, undo.RestoredOriginalPath);
        Assert.Single(Directory.GetFiles(_srcDir));
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Undo_RecreatesDeletedFolderOfOriginal()
    {
        var src = MakeFile(Path.Combine("sub", "a.txt"));
        var bytes = File.ReadAllBytes(src);
        var r = await _service.ImportAsync(src, deleteOriginal: true);
        Directory.Delete(Path.GetDirectoryName(src)!);

        await _service.UndoAsync(r.OperationId);

        Assert.Equal(bytes, File.ReadAllBytes(src));
    }

    [Fact]
    public async Task UndoBatch_WithDeletedOriginals_RestoresAll()
    {
        var batch = Guid.NewGuid().ToString("N");
        var a = MakeFile("a.txt", seed: 1);
        var b = MakeFile("b.txt", seed: 2);
        await _service.ImportAsync(a, batch, deleteOriginal: true);
        await _service.ImportAsync(b, batch, deleteOriginal: true);

        var results = await _service.UndoBatchAsync(batch);

        Assert.Equal(2, results.Count);
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
    }

    // ---------- восстановление после сбоя ----------

    [Fact]
    public void Recover_DeleteStartedAndOriginalGone_IsMarkedCompleted()
    {
        var opId = _service.Journal.Begin(OperationKind.DeleteOriginal, Path.Combine(_srcDir, "уже-удалён.txt"));

        _service.RecoverInterrupted();

        Assert.Equal(OperationStatus.Completed, _service.Journal.Get(opId)!.Status);
    }

    [Fact]
    public void Recover_DeleteStartedButOriginalStillThere_IsMarkedFailed()
    {
        var src = MakeFile("a.txt");
        var opId = _service.Journal.Begin(OperationKind.DeleteOriginal, src);

        _service.RecoverInterrupted();

        Assert.Equal(OperationStatus.Failed, _service.Journal.Get(opId)!.Status);
        Assert.True(File.Exists(src));
    }
}