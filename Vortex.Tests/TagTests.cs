using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Journal;
using Vortex.Core.Library;
using Vortex.Core.Tags;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class SystemTaggerTests
{
    [Theory]
    [InlineData("  Лаба  Физика ", "лаба физика")]
    [InlineData("ЛАБА", "лаба")]
    [InlineData("Лаба", "лаба")]
    [InlineData("Photo", "photo")]
    public void Normalize_IgnoresCaseAndExtraSpaces(string input, string expected)
        => Assert.Equal(expected, TagNames.Normalize(input));

    [Fact]
    public void Normalize_TreatsComposedAndDecomposedLettersAsSame()
        => Assert.Equal(TagNames.Normalize("Кра\u0439"), TagNames.Normalize("Кра\u0438\u0306"));

    [Fact]
    public void EmptyName_IsRejected()
        => Assert.Throws<ArgumentException>(() => TagNames.Normalize("   "));

    [Theory]
    [InlineData("photo.jpg", "Изображение", "Изображения")]
    [InlineData("PHOTO.JPG", "Изображение", "Изображения")]
    [InlineData("lecture.pdf", "Документ", "Документы")]
    [InlineData("movie.mkv", "Видео", "Видео")]
    [InlineData("data.xlsx", "Таблица", "Таблицы")]
    [InlineData("backup.zip", "Архив", "Архивы")]
    [InlineData("Program.cs", "Код", "Код")]
    [InlineData("noextension", "Другое", "Прочее")]
    [InlineData("file.unknownext", "Другое", "Прочее")]
    public void Classify_ByExtension(string fileName, string tag, string folder)
    {
        var c = SystemTagger.Classify(fileName);
        Assert.Equal(tag, c.TagName);
        Assert.Equal(folder, c.FolderName);
    }

    [Theory]
    [InlineData(0L, "Размер: малый")]
    [InlineData(1024L * 1024 - 1, "Размер: малый")]
    [InlineData(1024L * 1024, "Размер: средний")]
    [InlineData(100L * 1024 * 1024 - 1, "Размер: средний")]
    [InlineData(100L * 1024 * 1024, "Размер: большой")]
    public void SizeTag_Boundaries(long size, string expected)
        => Assert.Equal(expected, SystemTagger.SizeTag(size));

    [Fact]
    public void YearTag_UsesFileDate_AndSkipsAbsurdDates()
    {
        Assert.Equal("Год: 2026", SystemTagger.YearTag(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc)));
        Assert.Null(SystemTagger.YearTag(new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Null(SystemTagger.YearTag(new DateTime(2999, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void GetTagNames_ReturnsTypeSizeAndYear()
    {
        var tags = SystemTagger.GetTagNames("report.JPG", 500 * 1024, new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new[] { "Изображение", "Размер: малый", "Год: 2026" }, tags);
    }
}

public class TagIntegrationTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-tag-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly TagRepository _tags;

    public TagIntegrationTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(_srcDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _tags = new TagRepository(_db);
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

    [Fact]
    public async Task Import_Jpg_GetsImageTag()
    {
        var r = await _service.ImportAsync(MakeFile("photo.jpg"));

        var tags = _tags.GetFileTags(r.FileId);

        Assert.Contains(tags, t => t.Name == "Изображение" && t.Kind == "system" && t.Source == "system");
        Assert.Contains(tags, t => t.Name == "Размер: малый");
        Assert.Contains(tags, t => t.Name.StartsWith("Год: "));
    }

    [Fact]
    public async Task Import_KeepsOriginalFileDate_AndUsesItForYearTag()
    {
        var src = MakeFile("old.pdf");
        var date = new DateTime(2020, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(src, date);

        var r = await _service.ImportAsync(src);

        Assert.Equal(date, File.GetLastWriteTimeUtc(r.Imported.FullPath));
        Assert.Contains(_tags.GetFileTags(r.FileId), t => t.Name == "Год: 2020");
    }

    [Fact]
    public async Task TwoImages_ShareOneTagRow()
    {
        await _service.ImportAsync(MakeFile("a.jpg", seed: 1));
        await _service.ImportAsync(MakeFile("b.png", seed: 2));

        Assert.Equal(1, Count("SELECT COUNT(*) FROM tags WHERE name = 'Изображение'"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM file_tags ft JOIN tags t ON t.id = ft.tag_id WHERE t.name = 'Изображение'"));
    }

    [Fact]
    public async Task Undo_RemovesFileTagLinks()
    {
        var r = await _service.ImportAsync(MakeFile("a.jpg"));

        await _service.UndoAsync(r.OperationId);

        Assert.Equal(0, Count("SELECT COUNT(*) FROM file_tags"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
    }

    [Fact]
    public void EnsureTag_IsCaseInsensitive_AndKeepsFirstSpelling()
    {
        using var conn = _db.OpenConnection();
        var a = TagStore.EnsureTag(conn, null, "Лаба", "user");
        var b = TagStore.EnsureTag(conn, null, "  лаба ", "user");
        var c = TagStore.EnsureTag(conn, null, "ЛАБА", "user");

        Assert.Equal(a, b);
        Assert.Equal(a, c);
        Assert.Equal(1, Count("SELECT COUNT(*) FROM tags"));
        Assert.Equal("Лаба", Convert.ToString(Scalar("SELECT name FROM tags")));
        Assert.Equal(a, _tags.FindTagId("лАбА"));
    }

    [Fact]
    public void UniqueIndex_RejectsTwoTagsWithSameNormalizedName()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO tags (name, kind, name_norm) VALUES ('A', 'user', 'x'); " +
            "INSERT INTO tags (name, kind, name_norm) VALUES ('B', 'user', 'x');";
        Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
    }

    [Fact]
    public void CompleteImport_WithBadTag_RollsBackEverything()
    {
        var opId = _service.Journal.Begin(OperationKind.Import, "C:\\x\\a.jpg");
        var fake = new ImportedFile(Path.Combine(_lib.LibraryDir, "a.jpg"), "a.jpg", "abc", 10);

        Assert.Throws<ArgumentException>(() =>
            _service.Journal.CompleteImport(opId, fake, new[] { "Изображение", "   " }));

        Assert.Equal(0, Count("SELECT COUNT(*) FROM files"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM tags"));
        Assert.Equal(OperationStatus.Started, _service.Journal.Get(opId)!.Status);
    }

    private object? Scalar(string sql)
    {
        using var c = _db.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}