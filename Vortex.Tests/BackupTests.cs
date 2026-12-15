using Microsoft.Data.Sqlite;
using Vortex.Core.Backup;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class BackupTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-bak-" + Guid.NewGuid().ToString("N"));
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly BackupService _backup;

    private static readonly DateTime T0 = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

    public BackupTests()
    {
        Directory.CreateDirectory(_tmp);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _backup = new BackupService(_db, _lib);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private async Task ImportFilesAsync(int count, int seedStart = 0)
    {
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(_tmp, $"src{seedStart + i}.txt");
            File.WriteAllText(path, $"content {seedStart + i}");
            await _service.ImportAsync(path);
        }
    }

    private static long Scalar(string dbPath, string sql)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private long LiveCount(string sql) => Scalar(_db.FilePath, sql);

    [Fact]
    public async Task Backup_OpensAndHasTheSameTablesAndData()
    {
        await ImportFilesAsync(3);

        var info = _backup.CreateNow(T0);

        Assert.True(File.Exists(info.Path));
        Assert.EndsWith(".db", info.Path);
        Assert.Contains("vortex-20261220-100000", info.Path);
        Assert.Equal(LiveCount("SELECT COUNT(*) FROM files"), Scalar(info.Path, "SELECT COUNT(*) FROM files"));
        Assert.Equal(3, Scalar(info.Path, "SELECT COUNT(*) FROM files"));
        Assert.Equal(LiveCount("SELECT MAX(version) FROM schema_version"), Scalar(info.Path, "SELECT MAX(version) FROM schema_version"));
        Assert.Equal(LiveCount("SELECT COUNT(*) FROM sqlite_master WHERE type='table'"),
                     Scalar(info.Path, "SELECT COUNT(*) FROM sqlite_master WHERE type='table'"));
        Assert.True(info.SizeBytes > 0);
    }

    [Fact]
    public async Task Backup_IsASnapshot_LaterChangesAreNotInIt()
    {
        await ImportFilesAsync(2);
        var info = _backup.CreateNow(T0);

        await ImportFilesAsync(3, seedStart: 100);

        Assert.Equal(2, Scalar(info.Path, "SELECT COUNT(*) FROM files"));
        Assert.Equal(5, LiveCount("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public async Task RestoringByCopy_GivesAWorkingDatabase()
    {
        await ImportFilesAsync(4);
        var info = _backup.CreateNow(T0);

        // Ручное восстановление: копия кладётся на место vortex.db (без -wal и -shm) и открывается как обычная база
        var restored = Path.Combine(_tmp, "restored", "vortex.db");
        Directory.CreateDirectory(Path.GetDirectoryName(restored)!);
        File.Copy(info.Path, restored);
        var restoredDb = new VortexDatabase(restored);

        Assert.True(restoredDb.Initialize() >= 1);
        Assert.Equal(4, Scalar(restored, "SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public void Prune_KeepsOnlyTheLatestFive()
    {
        for (var i = 0; i < 8; i++) _backup.CreateNow(T0.AddHours(i));

        var deleted = _backup.Prune();

        var left = _backup.List();
        Assert.Equal(3, deleted);
        Assert.Equal(5, left.Count);
        Assert.Equal(T0.AddHours(7), left[0].CreatedUtc);      // новые первыми
        Assert.Equal(T0.AddHours(3), left[^1].CreatedUtc);     // три самые старые удалены
    }

    [Fact]
    public void CreateIfDue_SkipsWhenANewCopyAlreadyExists()
    {
        var first = _backup.CreateIfDue(T0);
        var tooSoon = _backup.CreateIfDue(T0.AddMinutes(10));
        var later = _backup.CreateIfDue(T0.AddHours(2));

        Assert.NotNull(first.Created);
        Assert.Null(tooSoon.Created);
        Assert.Contains("свежая копия", tooSoon.SkippedReason);
        Assert.NotNull(later.Created);
        Assert.Equal(2, _backup.List().Count);
    }

    [Fact]
    public void CreateIfDue_PrunesOldCopiesAfterwards()
    {
        for (var i = 0; i < 5; i++) _backup.CreateNow(T0.AddHours(i));

        var result = _backup.CreateIfDue(T0.AddHours(10));

        Assert.NotNull(result.Created);
        Assert.Equal(1, result.Deleted);
        Assert.Equal(5, _backup.List().Count);
    }

    [Fact]
    public void CreateIfDue_NoDatabaseYet_IsSkipped_AndDoesNotCreateOne()
    {
        var emptyLib = new LibraryPaths(Path.Combine(_tmp, "Fresh"));
        emptyLib.EnsureCreated();
        var db = new VortexDatabase(emptyLib.DatabasePath);

        var result = new BackupService(db, emptyLib).CreateIfDue(T0);

        Assert.Null(result.Created);
        Assert.Contains("ещё нет", result.SkippedReason);
        Assert.False(File.Exists(emptyLib.DatabasePath));
    }

    [Fact]
    public void TwoCopiesInTheSameSecond_DoNotOverwriteEachOther()
    {
        var a = _backup.CreateNow(T0);
        var b = _backup.CreateNow(T0);

        Assert.NotEqual(a.Path, b.Path);
        Assert.Equal(2, _backup.List().Count);
    }

    [Fact]
    public void StaleTemporaryFiles_AreCleaned_AndForeignFilesAreIgnored()
    {
        Directory.CreateDirectory(_lib.BackupsDir);
        var stale = Path.Combine(_lib.BackupsDir, "vortex-20260101-000000.db.tmp");
        var foreign = Path.Combine(_lib.BackupsDir, "notes.txt");
        File.WriteAllText(stale, "обрывок");
        File.WriteAllText(foreign, "мои заметки");

        _backup.CreateNow(T0);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(foreign));            // чужие файлы в папке не трогаем
        Assert.Single(_backup.List());
    }

    [Fact]
    public void List_IgnoresFilesWithUnexpectedNames()
    {
        Directory.CreateDirectory(_lib.BackupsDir);
        File.WriteAllText(Path.Combine(_lib.BackupsDir, "vortex-old.db"), "x");

        Assert.Empty(_backup.List());
    }

    [Fact]
    public async Task PathWithApostrophe_Works()
    {
        var lib = new LibraryPaths(Path.Combine(_tmp, "O'Brien"));
        lib.EnsureCreated();
        var db = new VortexDatabase(lib.DatabasePath);
        db.Initialize();
        var path = Path.Combine(_tmp, "a.txt");
        File.WriteAllText(path, "x");
        await new ImportService(db, lib).ImportAsync(path);

        var info = new BackupService(db, lib).CreateNow(T0);

        Assert.Equal(1, Scalar(info.Path, "SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public void CreateNow_WithoutDatabase_Throws()
    {
        var emptyLib = new LibraryPaths(Path.Combine(_tmp, "Fresh2"));
        emptyLib.EnsureCreated();
        var service = new BackupService(new VortexDatabase(emptyLib.DatabasePath), emptyLib);

        Assert.Throws<FileNotFoundException>(() => service.CreateNow(T0));
    }
}