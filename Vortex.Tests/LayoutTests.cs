using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class LibraryLayoutTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Jpg_GoesToImagesByFileMonth()
    {
        var modified = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(Path.Combine("Изображения", "2026-06"),
            LibraryLayout.SubfolderFor("photo.jpg", modified, Now));
    }

    [Fact]
    public void UnknownExtension_GoesToMisc()
        => Assert.Equal(Path.Combine("Прочее", "2026-06"),
            LibraryLayout.SubfolderFor("data.xyz", new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc), Now));

    [Theory]
    [InlineData(1601)]
    [InlineData(2999)]
    public void AbsurdDate_FallsBackToCurrentMonth(int year)
    {
        var modified = new DateTime(year, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(Path.Combine("Документы", "2026-12"),
            LibraryLayout.SubfolderFor("a.pdf", modified, Now));
    }
}

public class LayoutImportTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-lay-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;

    private static readonly DateTime Dec15 = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    public LayoutImportTests()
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

    private string MakeFile(string name, DateTime modifiedUtc, int size = 2000, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        var path = Path.Combine(_srcDir, name);
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, modifiedUtc);
        return path;
    }

    private string[] AllLibraryFiles() => Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories);

    private string[] AllLibraryFolders() => Directory.GetDirectories(_lib.LibraryDir, "*", SearchOption.AllDirectories);

    private string Text(string sql)
    {
        using var c = _db.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    // ---------- импорт ----------

    [Fact]
    public async Task Import_Jpg_LandsInImagesMonthFolder()
    {
        var r = await _service.ImportAsync(MakeFile("photo.jpg", Dec15));

        var expectedRel = Path.Combine("Изображения", "2026-12", "photo.jpg");
        Assert.Equal(expectedRel, r.Imported.RelativePath);
        Assert.True(File.Exists(Path.Combine(_lib.LibraryDir, expectedRel)));
        Assert.Equal(expectedRel, Text("SELECT rel_path FROM files"));
    }

    [Fact]
    public async Task SameName_DifferentMonths_DoNotCollide()
    {
        var a = await _service.ImportAsync(MakeFile("scan.pdf", new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc), seed: 1));
        var b = await _service.ImportAsync(MakeFile("scan.pdf", Dec15, seed: 2));

        Assert.Equal(Path.Combine("Документы", "2026-11", "scan.pdf"), a.Imported.RelativePath);
        Assert.Equal(Path.Combine("Документы", "2026-12", "scan.pdf"), b.Imported.RelativePath);
    }

    [Fact]
    public async Task SameName_SameMonth_GetsSuffix()
    {
        await _service.ImportAsync(MakeFile("a.jpg", Dec15, seed: 1));
        var second = await _service.ImportAsync(MakeFile("a.jpg", Dec15, seed: 2));

        Assert.Equal(Path.Combine("Изображения", "2026-12", "a (2).jpg"), second.Imported.RelativePath);
    }

    [Fact]
    public async Task FailedImport_LeavesNoEmptyFolders()
    {
        static void Corrupt(string p)
        {
            using var fs = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            fs.Seek(10, SeekOrigin.Begin);
            var b = fs.ReadByte();
            fs.Seek(10, SeekOrigin.Begin);
            fs.WriteByte((byte)(b ^ 0xFF));
        }

        var service = new ImportService(_db, _lib, new FileImporter { AfterWriteHook = Corrupt });

        await Assert.ThrowsAsync<CopyVerificationException>(
            () => service.ImportAsync(MakeFile("photo.jpg", Dec15)));

        Assert.Empty(AllLibraryFolders());
        Assert.Empty(AllLibraryFiles());
    }

    // ---------- отмена ----------

    [Fact]
    public async Task Undo_RemovesFileAndEmptyFolders_ButNotLibraryItself()
    {
        var r = await _service.ImportAsync(MakeFile("photo.jpg", Dec15));
        Assert.NotEmpty(AllLibraryFolders());

        await _service.UndoAsync(r.OperationId);

        Assert.Empty(AllLibraryFiles());
        Assert.Empty(AllLibraryFolders());
        Assert.True(Directory.Exists(_lib.LibraryDir));
    }

    [Fact]
    public async Task Undo_KeepsFolderThatStillHasOtherFiles()
    {
        var a = await _service.ImportAsync(MakeFile("a.jpg", Dec15, seed: 1));
        var b = await _service.ImportAsync(MakeFile("b.jpg", Dec15, seed: 2));
        var folder = Path.GetDirectoryName(a.Imported.FullPath)!;

        await _service.UndoAsync(a.OperationId);
        Assert.True(Directory.Exists(folder));
        Assert.True(File.Exists(b.Imported.FullPath));

        await _service.UndoAsync(b.OperationId);
        Assert.False(Directory.Exists(folder));
        Assert.Empty(AllLibraryFolders());
    }

    [Fact]
    public async Task Undo_ModifiedCopyGoesToTrash_AndFoldersAreCleaned()
    {
        var r = await _service.ImportAsync(MakeFile("photo.jpg", Dec15));
        File.AppendAllText(r.Imported.FullPath, "правки");

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(UndoOutcome.MovedToTrash, undo.Outcome);
        Assert.True(File.Exists(undo.TrashPath));
        Assert.Empty(AllLibraryFolders());
    }

    [Fact]
    public async Task Undo_CopyAlreadyGone_StillCleansEmptyFolders()
    {
        var r = await _service.ImportAsync(MakeFile("photo.jpg", Dec15));
        File.Delete(r.Imported.FullPath);

        var undo = await _service.UndoAsync(r.OperationId);

        Assert.Equal(UndoOutcome.AlreadyGone, undo.Outcome);
        Assert.Empty(AllLibraryFolders());
    }

    [Fact]
    public async Task Undo_AfterDeletedOriginal_RestoresAndCleansFolders()
    {
        var src = MakeFile("photo.jpg", Dec15);
        var bytes = File.ReadAllBytes(src);
        var r = await _service.ImportAsync(src, deleteOriginal: true);

        await _service.UndoAsync(r.OperationId);

        Assert.Equal(bytes, File.ReadAllBytes(src));
        Assert.Empty(AllLibraryFiles());
        Assert.Empty(AllLibraryFolders());
    }

    // ---------- защита подпапки ----------

    [Theory]
    [InlineData("..")]
    [InlineData("..\\outside")]
    [InlineData("Изображения\\..\\..\\outside")]
    public async Task Subfolder_CannotEscapeLibrary(string subfolder)
    {
        var src = MakeFile("a.jpg", Dec15);

        await Assert.ThrowsAsync<ArgumentException>(
            () => new FileImporter().CopyVerifiedAsync(src, _lib, null, default, subfolder));
    }

    [Fact]
    public async Task Subfolder_AbsolutePath_IsRejected()
    {
        var src = MakeFile("a.jpg", Dec15);
        var absolute = Path.Combine(_tmp, "elsewhere");

        await Assert.ThrowsAsync<ArgumentException>(
            () => new FileImporter().CopyVerifiedAsync(src, _lib, null, default, absolute));
    }
}