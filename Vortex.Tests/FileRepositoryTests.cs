using Microsoft.Data.Sqlite;
using System.Diagnostics;
using Vortex.Core.Files;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Core.Tags;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class SizeFormatTests
{
    [Theory]
    [InlineData(-5L, "0 Б")]
    [InlineData(0L, "0 Б")]
    [InlineData(1023L, "1023 Б")]
    [InlineData(1024L, "1 КБ")]
    [InlineData(1536L, "1,5 КБ")]
    [InlineData(1048576L, "1 МБ")]
    [InlineData(157286400L, "150 МБ")]
    [InlineData(5368709120L, "5 ГБ")]
    public void Format_UsesHumanUnits(long bytes, string expected)
        => Assert.Equal(expected, SizeFormat.Format(bytes));
}

public class FileRepositoryTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-repo-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly FileRepository _repo;
    private readonly TagRepository _tags;

    public FileRepositoryTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(_srcDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _repo = new FileRepository(_db);
        _tags = new TagRepository(_db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private string MakeFile(string name, int seed)
    {
        var data = new byte[1500];
        new Random(seed).NextBytes(data);
        var path = Path.Combine(_srcDir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public async Task TagCounts_ReflectImportedFiles_AndHaveNoEmptyTags()
    {
        await _service.ImportAsync(MakeFile("a.jpg", 1));
        await _service.ImportAsync(MakeFile("b.jpg", 2));
        await _service.ImportAsync(MakeFile("c.pdf", 3));

        var counts = _repo.GetTagCounts();

        Assert.Equal(2, counts.Single(t => t.Name == "Изображение").FileCount);
        Assert.Equal(1, counts.Single(t => t.Name == "Документ").FileCount);
        Assert.All(counts, t => Assert.True(t.FileCount > 0));
    }

    [Fact]
    public async Task FilterByTag_ShowsOnlyFilesWithThatTag()
    {
        await _service.ImportAsync(MakeFile("a.jpg", 1));
        await _service.ImportAsync(MakeFile("b.jpg", 2));
        await _service.ImportAsync(MakeFile("c.pdf", 3));
        var imageTag = _tags.FindTagId("Изображение");

        var images = _repo.GetFiles(imageTag);
        var all = _repo.GetFiles();

        Assert.Equal(new[] { "a.jpg", "b.jpg" }, images.Select(f => f.Name).OrderBy(n => n).ToArray());
        Assert.Equal(3, all.Count);
        Assert.Equal(3, _repo.CountFiles());
    }

    [Fact]
    public async Task Files_AreNewestFirst()
    {
        await _service.ImportAsync(MakeFile("first.txt", 1));
        await Task.Delay(20);
        await _service.ImportAsync(MakeFile("second.txt", 2));

        var files = _repo.GetFiles();

        Assert.Equal("second.txt", files[0].Name);
        Assert.Equal("first.txt", files[1].Name);
    }

    [Fact]
    public async Task AfterUndo_FileAndItsEmptyTagDisappearFromLists()
    {
        await _service.ImportAsync(MakeFile("a.jpg", 1));
        var pdf = await _service.ImportAsync(MakeFile("c.pdf", 3));

        await _service.UndoAsync(pdf.OperationId);

        Assert.DoesNotContain(_repo.GetTagCounts(), t => t.Name == "Документ");
        Assert.Single(_repo.GetFiles());
    }

    [Fact]
    public void UnknownTag_GivesEmptyList()
        => Assert.Empty(_repo.GetFiles(tagId: 987654));

    [Fact]
    public void FileRow_CarriesRelativePathSizeAndDate()
    {
        using (var conn = _db.OpenConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO files (name, rel_path, size_bytes, added_at) " +
                              "VALUES ('x.txt', 'Документы\\2026-12\\x.txt', 4242, '2026-12-15T10:30:00.0000000Z')";
            cmd.ExecuteNonQuery();
        }

        var row = _repo.GetFiles().Single();

        Assert.Equal("Документы\\2026-12\\x.txt", row.RelPath);
        Assert.Equal(4242, row.SizeBytes);
        Assert.Equal(new DateTime(2026, 12, 15, 10, 30, 0, DateTimeKind.Utc), row.AddedAtUtc.ToUniversalTime());
    }

    [Fact]
    public void FiveThousandRows_AreReadFast()
    {
        long tagId;
        using (var conn = _db.OpenConnection())
        {
            tagId = TagStore.EnsureTag(conn, null, "Изображение", "system");
            using var tx = conn.BeginTransaction();
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO files (name, rel_path, size_bytes, added_at) VALUES ($n, $r, 100, $t)";
            var pn = insert.Parameters.Add("$n", SqliteType.Text);
            var pr = insert.Parameters.Add("$r", SqliteType.Text);
            var pt = insert.Parameters.Add("$t", SqliteType.Text);

            for (var i = 0; i < 5000; i++)
            {
                pn.Value = $"file{i}.jpg";
                pr.Value = $"Изображения\\2026-12\\file{i}.jpg";
                pt.Value = DateTime.UtcNow.AddSeconds(-i).ToString("O");
                insert.ExecuteNonQuery();
            }

            using var link = conn.CreateCommand();
            link.Transaction = tx;
            link.CommandText = $"INSERT INTO file_tags (file_id, tag_id) SELECT id, {tagId} FROM files";
            link.ExecuteNonQuery();
            tx.Commit();
        }

        var sw = Stopwatch.StartNew();
        var rows = _repo.GetFiles(tagId);
        var counts = _repo.GetTagCounts();
        sw.Stop();

        Assert.Equal(5000, rows.Count);
        Assert.Equal(5000, counts.Single().FileCount);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"Слишком медленно: {sw.ElapsedMilliseconds} мс");
    }
}