using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Journal;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class ImportServiceTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-svc-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;

    public ImportServiceTests()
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

    private string MakeFile(string name, int size = 2000, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        var path = Path.Combine(_srcDir, name);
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

    private void Exec(string sql)
    {
        using var c = _db.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string TmpDir => Path.Combine(_lib.ServiceDir, "tmp");

    [Fact]
    public async Task Import_RegistersFileAndJournalsIt()
    {
        var src = MakeFile("a.txt");

        var r = await _service.ImportAsync(src);

        Assert.Equal(1, Count("SELECT COUNT(*) FROM files WHERE name = 'a.txt'"));
        var op = _service.Journal.Get(r.OperationId)!;
        Assert.Equal(OperationStatus.Completed, op.Status);
        Assert.Equal(r.FileId, op.FileId);
        Assert.Equal(r.Imported.Sha256, op.ContentHash);
        Assert.Equal(src, op.SourcePath);
    }

    [Fact]
    public async Task Undo_RestoresEverythingAsBefore()
    {
        var src = MakeFile("a.txt");
        var originalBytes = File.ReadAllBytes(src);

        var r = await _service.ImportAsync(src);
        Exec("INSERT INTO tags (id, name) VALUES (100, 'Текст')");
        Exec($"INSERT INTO file_tags (file_id, tag_id) VALUES ({r.FileId}, 100)");

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(UndoOutcome.Deleted, undo.Outcome);
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(TmpDir));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM file_tags"));
        Assert.Equal(originalBytes, File.ReadAllBytes(src)); // оригинал не тронут
        Assert.Equal(OperationStatus.Undone, _service.Journal.Get(r.OperationId)!.Status);
    }

    [Fact]
    public async Task Undo_CopyModifiedAfterImport_GoesToTrashInsteadOfBeingDeleted()
    {
        var r = await _service.ImportAsync(MakeFile("a.txt"));
        File.AppendAllText(r.Imported.FullPath, "мои правки");

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(UndoOutcome.MovedToTrash, undo.Outcome);
        Assert.True(File.Exists(undo.TrashPath));
        Assert.Contains("мои правки", File.ReadAllText(undo.TrashPath!));
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public async Task Undo_OriginalNoLongerExists_CopyGoesToTrash()
    {
        var src = MakeFile("a.txt");
        var r = await _service.ImportAsync(src);
        File.Delete(src);

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(UndoOutcome.MovedToTrash, undo.Outcome);
        Assert.True(File.Exists(undo.TrashPath));
    }

    [Fact]
    public async Task Undo_CopyAlreadyDeleted_CleansDatabase()
    {
        var r = await _service.ImportAsync(MakeFile("a.txt"));
        File.Delete(r.Imported.FullPath);

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(UndoOutcome.AlreadyGone, undo.Outcome);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public async Task Undo_Twice_Throws()
    {
        var r = await _service.ImportAsync(MakeFile("a.txt"));
        await _service.UndoAsync(r.OperationId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UndoAsync(r.OperationId));
    }

    [Fact]
    public async Task Import_VerificationFailure_IsJournaledAsFailed()
    {
        var service = new ImportService(_db, _lib, new FileImporter { AfterWriteHook = Corrupt });
        var src = MakeFile("a.txt", 5000);

        await Assert.ThrowsAsync<CopyVerificationException>(() => service.ImportAsync(src));

        var op = service.Journal.Recent(1)[0];
        Assert.Equal(OperationStatus.Failed, op.Status);
        Assert.False(string.IsNullOrEmpty(op.Note));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UndoBatch_UndoesEveryFileOfTheBatch()
    {
        var batch = Guid.NewGuid().ToString("N");
        await _service.ImportAsync(MakeFile("a.txt", seed: 1), batch);
        await _service.ImportAsync(MakeFile("b.txt", seed: 2), batch);
        await _service.ImportAsync(MakeFile("c.txt", seed: 3), batch);
        var other = await _service.ImportAsync(MakeFile("other.txt", seed: 4)); // не из пакета

        var results = await _service.UndoBatchAsync(batch);

        Assert.Equal(3, results.Count);
        Assert.All(results, x => Assert.Equal(UndoOutcome.Deleted, x.Outcome));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM files"));
        Assert.True(File.Exists(other.Imported.FullPath));
    }

    [Fact]
    public void Recover_MarksStartedOperationsAsFailed_AndCleansTmp()
    {
        var opId = _service.Journal.Begin(OperationKind.Import, "C:\\x\\y.txt");
        Directory.CreateDirectory(TmpDir);
        File.WriteAllText(Path.Combine(TmpDir, "stale.part"), "обрывок");

        var count = _service.RecoverInterrupted();

        Assert.Equal(1, count);
        Assert.Empty(Directory.GetFiles(TmpDir));
        Assert.Equal(OperationStatus.Failed, _service.Journal.Get(opId)!.Status);
    }

    private static void Corrupt(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Seek(10, SeekOrigin.Begin);
        var b = fs.ReadByte();
        fs.Seek(10, SeekOrigin.Begin);
        fs.WriteByte((byte)(b ^ 0xFF));
    }
}