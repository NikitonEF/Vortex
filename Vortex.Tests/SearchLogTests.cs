using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Core.Search;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class SearchLogTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-slog-" + Guid.NewGuid().ToString("N"));
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly SearchLog _log;

    public SearchLogTests()
    {
        Directory.CreateDirectory(_tmp);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _log = new SearchLog(_db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private static SearchLogEntry Entry(string query = "изо", string method = "bst", double ms = 0.004,
        int results = 1, int[]? ids = null)
        => new(query, method, ms, results, (ids ?? new[] { 7 }).Select(i => (long)i).ToList(), IndexSize: 12, Steps: 5, TreeHeight: 4);

    [Fact]
    public void Record_WritesAllFields()
    {
        var at = new DateTime(2026, 12, 20, 10, 30, 0, DateTimeKind.Utc);

        var id = _log.Record(Entry(), at);

        var row = _log.Recent(1).Single();
        Assert.Equal(id, row.Id);
        Assert.Equal(at, row.TimestampUtc.ToUniversalTime());
        Assert.Equal("изо", row.Query);
        Assert.Equal("bst", row.Method);
        Assert.Equal(0.004, row.ElapsedMs, 6);
        Assert.Equal(1, row.ResultCount);
        Assert.Equal(12, row.IndexSize);
        Assert.Equal(5, row.Steps);
        Assert.Equal(4, row.TreeHeight);
        Assert.Equal("[7]", row.ResultsJson);
    }

    [Fact]
    public async Task Record_CapturesCurrentLibrarySize()
    {
        var src = Path.Combine(_tmp, "a.txt");
        File.WriteAllText(src, "hello");
        await new ImportService(_db, _lib).ImportAsync(src);

        _log.Record(Entry());

        Assert.Equal(1, _log.Recent(1).Single().LibrarySize);
    }

    [Fact]
    public void Record_StoresAtMost50ResultIds_ButCountsAll()
    {
        var ids = Enumerable.Range(1, 80).ToArray();

        _log.Record(Entry(results: 80, ids: ids));

        var row = _log.Recent(1).Single();
        Assert.Equal(80, row.ResultCount);
        Assert.Equal(50, JsonSerializer.Deserialize<long[]>(row.ResultsJson!)!.Length);
    }

    [Fact]
    public void Record_BlankQuery_IsRejected()
        => Assert.Throws<ArgumentException>(() => _log.Record(Entry(query: "   ")));

    [Fact]
    public void Recent_IsNewestFirst_AndRespectsLimit()
    {
        _log.Record(Entry("а"));
        _log.Record(Entry("аб"));
        _log.Record(Entry("абв"));

        var rows = _log.Recent(2);

        Assert.Equal(new[] { "абв", "аб" }, rows.Select(r => r.Query).ToArray());
        Assert.Equal(3, _log.Count());
    }

    [Fact]
    public void MethodStats_ComputesCountAverageMedianP95AndMax()
    {
        foreach (var ms in new[] { 1.0, 2.0, 3.0, 4.0, 100.0 }) _log.Record(Entry(ms: ms));
        _log.Record(Entry(method: "avl", ms: 5.0));

        var stats = _log.GetMethodStats();

        var bst = stats.Single(s => s.Method == "bst");
        Assert.Equal(5, bst.Count);
        Assert.Equal(22.0, bst.AvgMs, 6);
        Assert.Equal(3.0, bst.MedianMs, 6);
        Assert.Equal(100.0, bst.P95Ms, 6);      // ближайший ранг: ceil(0,95 × 5) = 5-е значение
        Assert.Equal(100.0, bst.MaxMs, 6);
        var avl = stats.Single(s => s.Method == "avl");
        Assert.Equal(1, avl.Count);
        Assert.Equal(5.0, avl.MedianMs, 6);
    }

    [Fact]
    public void MethodStats_EvenCount_MedianIsAverageOfMiddleTwo()
    {
        foreach (var ms in new[] { 1.0, 2.0, 3.0, 10.0 }) _log.Record(Entry(ms: ms));

        Assert.Equal(2.5, _log.GetMethodStats().Single().MedianMs, 6);
    }

    [Fact]
    public void ExportCsv_WritesHeaderAndRows_WithQuotingAndBom()
    {
        _log.Record(Entry("простой"));
        _log.Record(Entry("с запятой, и \"кавычками\""));
        var path = Path.Combine(_tmp, "export.csv");

        var count = _log.ExportCsv(path);

        Assert.Equal(2, count);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());          // BOM: Excel увидит UTF-8
        var lines = File.ReadAllText(path, Encoding.UTF8).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("id,ts,query,method,elapsed_ms", lines[0].TrimStart('\uFEFF'));
        Assert.Equal(3, lines.Length);
        Assert.Contains("простой,bst,0.004", lines[1]);
        Assert.Contains("\"с запятой, и \"\"кавычками\"\"\"", lines[2]);
    }

    [Fact]
    public void Migration_AddsResearchColumns()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info('search_log')";
        var columns = new List<string>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) columns.Add(r.GetString(0));

        Assert.Contains("index_size", columns);
        Assert.Contains("steps", columns);
        Assert.Contains("tree_height", columns);
    }

    [Fact]
    public void TagIndex_MaxHeight_ReportsTheTallerTree()
    {
        var index = TagIndex.Build(new[]
        {
            new TagEntry(1, "а", new long[] { 1 }),     // кириллица, вставка по алфавиту: цепочка из трёх
            new TagEntry(2, "б", new long[] { 1 }),
            new TagEntry(3, "в", new long[] { 1 }),
            new TagEntry(4, "photo", new long[] { 1 })  // латиница: одно дерево из одного узла
        });

        Assert.Equal(3, index.MaxHeight);
    }

    [Fact]
    public async Task EntryFromRealSearch_CarriesIndexSizeStepsAndHeight()
    {
        var service = new ImportService(_db, _lib);
        foreach (var name in new[] { "a.jpg", "b.pdf" })
        {
            var p = Path.Combine(_tmp, name);
            File.WriteAllText(p, name);
            await service.ImportAsync(p);
        }
        var index = new TagIndexLoader(_db).Load();
        var result = index.Search("изо");

        _log.Record(SearchLogEntry.From("изо", result, index));

        var row = _log.Recent(1).Single();
        Assert.Equal(index.TagCount, row.IndexSize);
        Assert.Equal(result.NodesVisited, row.Steps);
        Assert.Equal(index.MaxHeight, row.TreeHeight);
        Assert.Equal(result.Hits.Count, row.ResultCount);
        Assert.True(row.Steps > 0);
    }

    [Fact]
    public void ParallelRecording_LosesNothing()
    {
        Parallel.For(0, 20, i => _log.Record(Entry($"запрос{i}")));

        Assert.Equal(20, _log.Count());
    }
}