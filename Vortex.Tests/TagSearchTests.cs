using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Formats.Tar;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Core.Search;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class TagBstTests
{
    private static TagBst Build(params string[] keys)
    {
        var tree = new TagBst();
        for (var i = 0; i < keys.Length; i++)
            tree.Insert(keys[i], keys[i], i + 1);
        return tree;
    }

    [Fact]
    public void Insert_ThenFind_ReturnsTheNode()
    {
        var tree = Build("м", "б", "я", "а", "г");

        var node = tree.Find("я", out var comparisons);

        Assert.NotNull(node);
        Assert.Equal("я", node!.Key);
        Assert.Equal(2, comparisons);   // корень «м», затем «я»
        Assert.Equal(5, tree.Count);
    }

    [Fact]
    public void Find_MissingKey_ReturnsNull()
        => Assert.Null(Build("б", "а", "в").Find("г"));

    [Fact]
    public void Insert_SameKeyTwice_DoesNotCreateSecondNode()
    {
        var tree = new TagBst();
        var first = tree.Insert("лаба", "Лаба", 1);
        var second = tree.Insert("лаба", "ЛАБА", 2);

        Assert.Same(first, second);
        Assert.Equal(1, tree.Count);
        Assert.Equal("Лаба", second.DisplayName);
    }

    [Fact]
    public void InOrder_IsSortedAscending()
    {
        var tree = Build("м", "б", "я", "а", "г", "ю", "в");

        Assert.Equal(new[] { "а", "б", "в", "г", "м", "ю", "я" }, tree.InOrder().Select(n => n.Key).ToArray());
    }

    [Fact]
    public void FindByPrefix_ReturnsExactlyTheMatchingKeys_InOrder()
    {
        var tree = Build("изображение", "документ", "год: 2026", "размер: малый", "изо", "иван", "и", "видео", "архив");

        var hits = tree.FindByPrefix("из", out _);

        Assert.Equal(new[] { "изо", "изображение" }, hits.Select(n => n.Key).ToArray());
    }

    [Fact]
    public void FindByPrefix_EmptyPrefix_ReturnsEverything()
    {
        var tree = Build("в", "а", "б");

        Assert.Equal(new[] { "а", "б", "в" }, tree.FindByPrefix("", out _).Select(n => n.Key).ToArray());
    }

    [Fact]
    public void FindByPrefix_NoMatches_ReturnsEmpty()
        => Assert.Empty(Build("б", "а", "в").FindByPrefix("яя", out _));

    [Fact]
    public void FindByPrefix_AgreesWithPlainFiltering_OnRandomData()
    {
        var rnd = new Random(7);
        var keys = Enumerable.Range(0, 2000)
            .Select(_ => new string(Enumerable.Range(0, rnd.Next(1, 6)).Select(__ => (char)('а' + rnd.Next(6))).ToArray()))
            .Distinct()
            .ToList();
        var tree = Build(keys.ToArray());

        foreach (var prefix in new[] { "а", "аб", "вга", "е", "ддд", "" })
        {
            var expected = keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                               .OrderBy(k => k, StringComparer.Ordinal).ToArray();
            var actual = tree.FindByPrefix(prefix, out _).Select(n => n.Key).ToArray();
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void SortedInsertion_DegeneratesIntoAChain_ButStillWorks()
    {
        var tree = new TagBst();
        for (var i = 0; i < 10_000; i++)
            tree.Insert($"tag{i:D5}", $"tag{i}", i);

        Assert.Equal(10_000, tree.Height());        // цепочка; итеративные методы не переполняют стек
        var last = tree.Find("tag09999", out var comparisons);
        Assert.NotNull(last);
        Assert.Equal(10_000, comparisons);
        Assert.Equal(10_000, tree.InOrder().Count());
    }

    [Fact]
    public void RandomInsertion_GivesAShallowTree()
    {
        var keys = Enumerable.Range(0, 10_000).Select(i => $"tag{i:D5}").ToList();
        var rnd = new Random(42);
        var shuffled = keys.OrderBy(_ => rnd.Next()).ToList();

        var tree = new TagBst();
        for (var i = 0; i < shuffled.Count; i++)
            tree.Insert(shuffled[i], shuffled[i], i);

        Assert.True(tree.Height() < 60, $"Высота {tree.Height()}");
    }
}

public class TagIndexTests
{
    private static TagIndex Sample() => TagIndex.Build(new[]
    {
        new TagEntry(1, "Изображение", new long[] { 10, 11 }),
        new TagEntry(2, "Документ", new long[] { 12 }),
        new TagEntry(3, "Photo", new long[] { 13 }),
        new TagEntry(4, "Год: 2026", new long[] { 10, 11, 12, 13 }),
        new TagEntry(5, "2026-notes", new long[] { 12 }),
        new TagEntry(6, "Лаба", new long[] { 14 }),
    });

    [Fact]
    public void Tags_AreRoutedToCyrillicOrLatinTree()
    {
        var index = Sample();

        Assert.Equal(4, index.Cyrillic.Count);   // Изображение, Документ, Год, Лаба
        Assert.Equal(2, index.Latin.Count);      // Photo, 2026-notes (латиница и прочее)
        Assert.Equal(6, index.TagCount);
    }

    [Theory]
    [InlineData("изо", "Изображение")]
    [InlineData("ИЗО", "Изображение")]
    [InlineData("  изо  ", "Изображение")]
    [InlineData("pho", "Photo")]
    [InlineData("PHO", "Photo")]
    [InlineData("2026", "2026-notes")]
    public void Search_FindsTagsByPrefix_IgnoringCaseAndSpaces(string query, string expectedName)
    {
        var result = Sample().Search(query);

        Assert.Equal(expectedName, Assert.Single(result.Hits).Name);
        Assert.Equal("bst", result.Method);
    }

    [Fact]
    public void Search_ReturnsFileIdsOfTheTag()
    {
        var hit = Sample().Search("изо").Hits.Single();

        Assert.Equal(new long[] { 10, 11 }, hit.FileIds.ToArray());
        Assert.Equal(2, hit.FileCount);
    }

    [Fact]
    public void Search_EmptyQuery_ReturnsNothing()
        => Assert.Empty(Sample().Search("   ").Hits);

    [Fact]
    public void Exact_FindsByFullName_AndNotByPrefix()
    {
        var index = Sample();

        Assert.NotNull(index.Exact("лАБа"));
        Assert.Null(index.Exact("лаб"));
    }
}

public class TagIndexLoaderTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-idx-" + Guid.NewGuid().ToString("N"));
    private readonly string _srcDir;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly TagIndexLoader _loader;

    public TagIndexLoaderTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(_srcDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _loader = new TagIndexLoader(_db);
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
    public async Task Index_BuiltFromDatabase_FindsTagWithItsFiles()
    {
        var a = await _service.ImportAsync(MakeFile("a.jpg", 1));
        var b = await _service.ImportAsync(MakeFile("b.jpg", 2));
        await _service.ImportAsync(MakeFile("c.pdf", 3));

        var index = _loader.Load();
        var hit = index.Search("изо").Hits.Single();

        Assert.Equal("Изображение", hit.Name);
        Assert.Equal(new[] { a.FileId, b.FileId }.OrderBy(x => x).ToArray(), hit.FileIds.OrderBy(x => x).ToArray());
        Assert.Single(index.Search("док").Hits);
        Assert.NotEmpty(index.Search("раз").Hits);   // «Размер: малый»
    }

    [Fact]
    public async Task Index_AfterUndo_NoLongerHasTheEmptyTag()
    {
        await _service.ImportAsync(MakeFile("a.jpg", 1));
        var pdf = await _service.ImportAsync(MakeFile("c.pdf", 3));
        Assert.NotEmpty(_loader.Load().Search("док").Hits);

        await _service.UndoAsync(pdf.OperationId);

        Assert.Empty(_loader.Load().Search("док").Hits);
    }

    [Fact]
    public void EmptyDatabase_GivesEmptyIndex()
        => Assert.Equal(0, _loader.Load().TagCount);
}

/// <summary>Замеры для исследовательской части: BST при отсортированной и случайной вставке.</summary>
public class TagTreeBenchmarkTests
{
    private static (int Height, double AvgComparisons, double LookupMsPer1000, double BuildMs) Measure(IList<string> insertOrder, IList<string> queries)
    {
        var tree = new TagBst();

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < insertOrder.Count; i++)
            tree.Insert(insertOrder[i], insertOrder[i], i);
        var buildMs = sw.Elapsed.TotalMilliseconds;

        long totalComparisons = 0;
        sw.Restart();
        foreach (var q in queries)
        {
            tree.Find(q, out var c);
            totalComparisons += c;
        }
        var lookupMs = sw.Elapsed.TotalMilliseconds;

        return (tree.Height(), (double)totalComparisons / queries.Count, lookupMs * 1000 / queries.Count, buildMs);
    }

    [Fact]
    public void SortedVersusRandomInsertion_10000Tags()
    {
        var sorted = Enumerable.Range(0, 10_000).Select(i => $"tag{i:D5}").ToList();
        var rnd = new Random(42);
        var random = sorted.OrderBy(_ => rnd.Next()).ToList();
        var queries = Enumerable.Range(0, 1000).Select(_ => sorted[rnd.Next(sorted.Count)]).ToList();

        var s = Measure(sorted, queries);
        var r = Measure(random, queries);

        // Цифры для текста диплома: сохраняем в файл во временной папке (при успешном тесте вывод не показывается)
        var report = string.Join(Environment.NewLine,
            "10 000 тегов, 1000 случайных точных запросов",
            $"Отсортированная вставка: высота {s.Height}, среднее сравнений {s.AvgComparisons:F1}, " +
            $"поиск {s.LookupMsPer1000:F3} мс на 1000 запросов, построение {s.BuildMs:F1} мс",
            $"Случайная вставка:       высота {r.Height}, среднее сравнений {r.AvgComparisons:F1}, " +
            $"поиск {r.LookupMsPer1000:F3} мс на 1000 запросов, построение {r.BuildMs:F1} мс");
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "vortex-benchmark-bst.txt"), report);

        Assert.Equal(10_000, s.Height);
        Assert.True(r.Height < 60);
        Assert.True(s.AvgComparisons > r.AvgComparisons * 20, "Цепочка должна быть заметно медленнее случайного дерева");
    }
}