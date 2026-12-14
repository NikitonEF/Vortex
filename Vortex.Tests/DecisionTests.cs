using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class DecisionTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-dec-" + Guid.NewGuid().ToString("N"));
    private readonly string _drop;
    private readonly LibraryPaths _lib;
    private readonly VortexDatabase _db;
    private readonly ImportService _service;
    private readonly BatchImporter _batch;

    private static readonly ImportOptions Default = new(IncludeSubfolders: true, SkipProgramFolders: true);

    public DecisionTests()
    {
        _drop = Path.Combine(_tmp, "Downloads");
        Directory.CreateDirectory(_drop);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
        _db = new VortexDatabase(_lib.DatabasePath);
        _db.Initialize();
        _service = new ImportService(_db, _lib);
        _batch = new BatchImporter(_service, _lib, new DuplicateFinder(_db, _lib));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private static string Touch(string dir, string name, string content = "x")
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Bytes(string dir, string name, int size)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private long Count(string sql)
    {
        using var c = _db.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // ---------- решение по каждой подозрительной папке ----------

    [Fact]
    public async Task ResolveSuspicious_SelectedFolders_OnlySkipsTheChosenOnes()
    {
        var tools = Path.Combine(_drop, "Tools");
        var lab = Path.Combine(_drop, "Lab");
        Touch(tools, "a.dll");
        var labExe = Touch(lab, "lab.exe");
        var labPdf = Touch(lab, "lab.pdf");
        var lecture = Touch(Path.Combine(_drop, "Лекции"), "лекция.pdf", "lecture");

        var plan = await _batch.AnalyzeAsync(new[] { _drop }, options: Default);
        Assert.Equal(2, plan.SuspiciousFolders.Count);

        var resolved = plan.ResolveSuspicious(new[] { tools });

        Assert.Equal(new[] { lecture, labExe, labPdf }.OrderBy(x => x).ToArray(), resolved.Files.OrderBy(x => x).ToArray());
        Assert.Equal(tools, Assert.Single(resolved.SkippedFolders).FolderPath);
        Assert.Empty(resolved.SuspiciousFolders);
    }

    [Fact]
    public async Task ResolveSuspicious_EmptySelection_KeepsEverything()
    {
        Touch(Path.Combine(_drop, "Tools"), "a.dll");
        var plan = await _batch.AnalyzeAsync(new[] { _drop }, options: Default);

        var resolved = plan.ResolveSuspicious(Array.Empty<string>());

        Assert.Single(resolved.Files);
        Assert.Empty(resolved.SkippedFolders);
        Assert.Empty(resolved.SuspiciousFolders);
    }

    [Fact]
    public async Task ResolveSuspicious_UnknownFolderPath_IsIgnored()
    {
        Touch(Path.Combine(_drop, "Tools"), "a.dll");
        var plan = await _batch.AnalyzeAsync(new[] { _drop }, options: Default);

        var resolved = plan.ResolveSuspicious(new[] { Path.Combine(_drop, "NoSuchFolder") });

        Assert.Single(resolved.Files);
        Assert.Empty(resolved.SkippedFolders);
    }

    // ---------- решение по каждому дубликату ----------

    [Fact]
    public async Task ResolveDuplicates_OnlySelectedAreSkipped_OthersAreImportedAnyway()
    {
        var originals = new[] { 1, 2, 3 }.Select(i => Touch(Path.Combine(_tmp, "orig"), $"o{i}.txt", $"content-{i}")).ToList();
        foreach (var o in originals) await _service.ImportAsync(o);
        var copies = new[] { 1, 2, 3 }.Select(i => Touch(_drop, $"copy{i}.txt", $"content-{i}")).ToList();

        var plan = await _batch.AnalyzeAsync(new[] { _drop }, options: Default);
        Assert.Equal(3, plan.Duplicates.Count);

        var resolved = plan.ResolveDuplicates(new[] { copies[0], copies[1] });   // третий пользователь хочет оставить
        Assert.Equal(2, resolved.Duplicates.Count);

        var result = await _batch.ImportAsync(resolved, DuplicateHandling.Skip);

        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(2, result.DuplicateCount);
        Assert.Equal(4, Count("SELECT COUNT(*) FROM files"));        // 3 было + 1 импортирован «всё равно»
    }

    [Fact]
    public async Task ResolveDuplicates_SkippingAll_BehavesLikeTheShortChoice()
    {
        var o = Touch(Path.Combine(_tmp, "orig"), "o.txt", "same");
        await _service.ImportAsync(o);
        var copy = Touch(_drop, "copy.txt", "same");
        var plan = await _batch.AnalyzeAsync(new[] { _drop }, options: Default);

        var result = await _batch.ImportAsync(plan.ResolveDuplicates(new[] { copy }), DuplicateHandling.Skip);

        Assert.Equal(0, result.ImportedCount);
        Assert.Equal(1, result.DuplicateCount);
    }

    [Fact]
    public async Task ResolveDuplicates_KeepsOtherPlanData()
    {
        var o = Touch(Path.Combine(_tmp, "orig"), "o.txt", "same");
        await _service.ImportAsync(o);
        var copy = Touch(_drop, "copy.txt", "same");
        Touch(Path.Combine(_drop, "Tools"), "a.dll");
        var plan = await _batch.AnalyzeAsync(new[] { _drop }, options: Default);

        var resolved = plan.ResolveDuplicates(new[] { copy });

        Assert.Equal(plan.Files, resolved.Files);
        Assert.Equal(plan.SuspiciousFolders, resolved.SuspiciousFolders);
        Assert.Equal(plan.Notes, resolved.Notes);
    }

    // ---------- описание содержимого ----------

    [Fact]
    public void Summarize_CountsFilesSizeAndTypes()
    {
        var dir = Path.Combine(_tmp, "folder");
        var files = new[]
        {
            Bytes(dir, "a.dll", 100), Bytes(dir, "b.dll", 200), Bytes(dir, "c.jpg", 1000), Bytes(dir, "d.txt", 0)
        };

        var summary = DecisionDescriber.Summarize(files);

        Assert.Equal(4, summary.FileCount);
        Assert.Equal(1300, summary.TotalBytes);
        Assert.Equal("2 dll, 1 jpg, 1 txt", summary.TypesText);
        Assert.Equal(new[] { "a.dll", "b.dll", "c.jpg", "d.txt" }, summary.SampleNames.ToArray());
        Assert.Contains("4 файла", summary.Line);
        Assert.Contains("КБ", summary.Line);
    }

    [Theory]
    [InlineData(6, "ещё 2 типа")]
    [InlineData(9, "ещё 5 типов")]
    public void Summarize_ManyTypes_AreShortened(int types, string expectedTail)
    {
        var dir = Path.Combine(_tmp, "many");
        var files = Enumerable.Range(0, types).Select(i => Bytes(dir, $"f{i}.t{i}", 1)).ToList();

        var summary = DecisionDescriber.Summarize(files);

        Assert.EndsWith(expectedTail, summary.TypesText);
        Assert.Equal(4 + 1, summary.TypesText.Split(", ").Length);   // четыре типа и «ещё N»
    }

    [Fact]
    public void Summarize_FileWithoutExtension_IsNamed()
    {
        var file = Bytes(Path.Combine(_tmp, "x"), "Makefile", 5);

        Assert.Equal("1 без расширения", DecisionDescriber.Summarize(new[] { file }).TypesText);
    }

    [Fact]
    public void Summarize_MissingFile_DoesNotThrow()
    {
        var summary = DecisionDescriber.Summarize(new[] { Path.Combine(_tmp, "нет", "x.dll") });

        Assert.Equal(1, summary.FileCount);
        Assert.Equal(0, summary.TotalBytes);
    }

    [Theory]
    [InlineData(1, "файл")]
    [InlineData(2, "файла")]
    [InlineData(5, "файлов")]
    [InlineData(11, "файлов")]
    [InlineData(21, "файл")]
    [InlineData(104, "файла")]
    public void Plural_FollowsRussianRules(int n, string expected)
        => Assert.Equal(expected, DecisionDescriber.Plural(n, "файл", "файла", "файлов"));

    // ---------- сравнение дубликатов ----------

    [Fact]
    public async Task DescribeDuplicate_ShowsBothPlacesAndFacts()
    {
        var original = Touch(Path.Combine(_tmp, "orig"), "photo.jpg", new string('a', 3000));
        await _service.ImportAsync(original);
        var copy = Touch(_drop, "photo-copy.jpg", new string('a', 3000));
        var duplicate = await new DuplicateFinder(_db, _lib).FindAsync(copy);
        Assert.NotNull(duplicate);

        var (newLine, existingLine) = DecisionDescriber.DescribeDuplicate(copy, duplicate!, _lib);

        Assert.Contains(copy, newLine);
        Assert.Contains("КБ", newLine);
        Assert.Contains(duplicate!.RelPath, existingLine);
        Assert.Contains("КБ", existingLine);
        Assert.Contains("изменён", existingLine);
    }

    [Fact]
    public void DescribeDuplicate_LibraryFileMissing_DoesNotThrow()
    {
        var copy = Touch(_drop, "a.txt");
        var ghost = new DuplicateOf(1, "a.txt", Path.Combine("Документы", "2026-12", "a.txt"));

        var (_, existingLine) = DecisionDescriber.DescribeDuplicate(copy, ghost, _lib);

        Assert.Contains("недоступен", existingLine);
    }
}