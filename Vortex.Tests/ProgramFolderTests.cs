using Microsoft.Data.Sqlite;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

/// <summary>
/// Структуры папок воспроизведены по реальным примерам пользователя (скриншоты папок с играми и раздачами).
/// Файлы пустые: для оценки важны только имена.
/// </summary>
public class ProgramFolderTests : IDisposable
{
    private sealed record Structure(string Name, string[] Files, string[] Folders);

    private static readonly Structure[] Structures =
    {
        new("10thInstallTora",
            new[] { "ReadMe.txt", "setup.exe", "SETUP.LST", "test.txt(ReddyMikks).txt", "tora.CAB", "tora.exe" },
            new[] { "Support", "TORA_HAMDY A. TAHA" }),

        new("Abiotic Factor",
            new[] { "AbioticFactor.exe", "Manifest_DebugFiles_Win64.txt", "Manifest_NonUFSFiles_Win64.txt", "Manifest_UFSFiles_Win64.txt" },
            new[] { "AbioticFactor", "Engine" }),

        new("Am I Nima [by etiska]",
            new[] { "Am I Nima.exe", "README ME.txt", "steam_controller_configs.vdf", "steam_IGA.vdf", "UnityCrashHandler64.exe", "UnityPlayer.dll" },
            new[] { "Am I Nima_Data", "MonoBleedingEdge" }),

        new("Aseprite",
            new[] { "Aseprite.exe", "aseprite_crashpad_handler.exe", "aseprite-thumbnailer.dll", "EULA.txt", "README.html" },
            new[] { "data", "docs", "Uninstall" }),

        new("Cities Skylines",
            new[]
            {
                "Cities.exe", "dowser.exe", "icon.ico", "launcher-installer-windows_2024.10.msi", "launcher-settings.json",
                "steam_api64.dll", "steam_api.rne", "steam_emu.ini", "ThirdPartyLicenses.txt", "Torrent-Igruha.Org.url",
                "unins000.dat", "unins000.exe"
            },
            new[] { "255710_Achievements", "Cities_Data", "Files", "LauncherAssets", "Mono", "Tools" }),

        new("County.of.Fortune",
            new[] { "_INSTALL TUTORIAL.txt", "IGG-GAMES.COM.url", "OneHack.Us.txt", "PCGAMESTORRENTS.COM.url", "README.txt" },
            new[] { "game" }),

        new("RimWorld",
            new[] { "data.bin", "setup.exe" },
            Array.Empty<string>()),

        new("The Banner Saga 2",
            new[] { "autorun.inf", "data.bin", "data1.bin", "setup.exe" },
            new[] { "Redist" }),

        new("Warcraft 3",
            new[] { "data.bin", "setup.exe" },
            Array.Empty<string>()),

        new("Ryujinx",
            new[]
            {
                "alsoft.ini", "av_libglesv2.dll", "avcodec-60.dll", "avutil-58.dll", "glfw3.dll", "libHarfBuzzSharp.dll",
                "libSkiaSharp.dll", "libsoundio.dll", "LICENSE.txt", "OpenAL32.dll", "Ryujinx.exe", "SDL3.dll", "THIRDPARTY.md"
            },
            new[] { "Logs" }),
    };

    public static IEnumerable<object[]> StructureNames => Structures.Select(s => new object[] { s.Name });

    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-prog-" + Guid.NewGuid().ToString("N"));
    private readonly string _drop;

    private static readonly ImportOptions Default = new(IncludeSubfolders: true, SkipProgramFolders: true);

    public ProgramFolderTests()
    {
        _drop = Path.Combine(_tmp, "Downloads");
        Directory.CreateDirectory(_drop);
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

    private string MakeStructure(string parent, string name)
    {
        var s = Structures.Single(x => x.Name == name);
        var dir = Path.Combine(parent, s.Name);
        Directory.CreateDirectory(dir);
        foreach (var f in s.Files) Touch(dir, f);
        foreach (var d in s.Folders) Directory.CreateDirectory(Path.Combine(dir, d));
        return dir;
    }

    private (string Pdf, string Docx) MakeLectures(string parent)
    {
        var pdf = Touch(Path.Combine(parent, "Лекции"), "лекция1.pdf", "pdf");
        var docx = Touch(Path.Combine(parent, "Лекции", "Лабы"), "лаба1.docx", "docx");
        return (pdf, docx);
    }

    // ---------- реальные структуры пользователя ----------

    [Theory]
    [MemberData(nameof(StructureNames))]
    public void ProgramFolderInsideDroppedFolder_IsSkipped_AndLecturesNextToItAreTaken(string name)
    {
        var program = MakeStructure(_drop, name);
        var (pdf, docx) = MakeLectures(_drop);

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Equal(new[] { docx, pdf }.OrderBy(x => x).ToArray(), result.Files.OrderBy(x => x).ToArray());
        var skipped = Assert.Single(result.SkippedFolders);
        Assert.Equal(program, skipped.FolderPath);
        Assert.False(string.IsNullOrWhiteSpace(skipped.Reason));
    }

    [Theory]
    [MemberData(nameof(StructureNames))]
    public void ProgramFolderDroppedDirectly_IsSkippedWithReason(string name)
    {
        var program = MakeStructure(_drop, name);

        var result = BatchImporter.ExpandWithReport(new[] { program }, Default);

        Assert.Empty(result.Files);
        Assert.Equal(program, Assert.Single(result.SkippedFolders).FolderPath);
    }

    [Fact]
    public void Reasons_NameTheFoundMarker()
    {
        var unity = MakeStructure(_drop, "Am I Nima [by etiska]");
        var aseprite = MakeStructure(_drop, "Aseprite");
        var installer = MakeStructure(_drop, "Warcraft 3");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);
        string Reason(string dir) => result.SkippedFolders.Single(f => f.FolderPath == dir).Reason;

        Assert.Contains("Unity", Reason(unity));
        Assert.True(Reason(aseprite).Contains("crashpad_handler") || Reason(aseprite).Contains("Uninstall"));
        Assert.Contains("setup.exe", Reason(installer));
    }

    // ---------- что НЕ должно пропускаться ----------

    [Fact]
    public void OrdinaryFolders_AreNotSkipped()
    {
        Touch(Path.Combine(_drop, "Фото"), "1.jpg");
        Touch(Path.Combine(_drop, "Фото"), "2.png");
        Touch(Path.Combine(_drop, "Код"), "main.py");
        Touch(Path.Combine(_drop, "Код"), "notes.txt");
        Touch(Path.Combine(_drop, "Лекции"), "repack.pdf");   // «repack» не в служебном файле, а в pdf
        var (pdf, docx) = MakeLectures(_drop);

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Empty(result.SkippedFolders);
        Assert.Equal(7, result.Files.Count);
    }

    [Fact]
    public void DownloadsRoot_WithLooseInstallerAndPhoto_IsNotSkipped()
    {
        Touch(_drop, "setup.exe");
        Touch(_drop, "data.bin");
        Touch(_drop, "photo.jpg");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Empty(result.SkippedFolders);
        Assert.Equal(3, result.Files.Count);
    }

    [Fact]
    public void SingleSetupExeWithDocuments_IsNotAnInstallerPackage()
    {
        var docs = Path.Combine(_drop, "Docs");
        Touch(docs, "setup.exe");
        Touch(docs, "report.pdf");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Empty(result.SkippedFolders);
        Assert.Equal(2, result.Files.Count);
    }

    [Fact]
    public void ProjectFolder_WithGit_IsSkipped_AndNestedContentIsNotVisited()
    {
        var project = Path.Combine(_drop, "MyProject");
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        Touch(Path.Combine(project, "src"), "main.cs");
        Directory.CreateDirectory(Path.Combine(project, "src", "node_modules"));

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Empty(result.Files);
        var skipped = Assert.Single(result.SkippedFolders);   // одна запись: вложенное отдельно не перечисляется
        Assert.Contains("проект", skipped.Reason);
    }

    [Fact]
    public void ExplicitFile_InsideProgramFolder_IsAlwaysTaken()
    {
        var aseprite = MakeStructure(_drop, "Aseprite");
        var exe = Path.Combine(aseprite, "Aseprite.exe");

        var result = BatchImporter.ExpandWithReport(new[] { exe }, Default);

        Assert.Equal(new[] { exe }, result.Files.ToArray());
        Assert.Empty(result.SkippedFolders);
    }

    // ---------- настройки ----------

    [Fact]
    public void SkipOff_ImportsProgramFilesToo()
    {
        MakeStructure(_drop, "Aseprite");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, new ImportOptions(true, SkipProgramFolders: false));

        Assert.Empty(result.SkippedFolders);
        Assert.Equal(5, result.Files.Count);   // 5 файлов в папке Aseprite
    }

    [Fact]
    public void SubfoldersOff_TakesOnlyTopLevelFiles()
    {
        var top = Touch(_drop, "a.txt");
        Touch(Path.Combine(_drop, "Sub"), "b.txt");
        MakeStructure(_drop, "Aseprite");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, new ImportOptions(IncludeSubfolders: false, SkipProgramFolders: true));

        Assert.Equal(new[] { top }, result.Files.ToArray());
        Assert.Empty(result.SkippedFolders);   // вложенное не трогали, значит и не отчитываемся
    }

    [Fact]
    public void LegacyExpand_StillGoesIntoEveryFolder()
    {
        MakeStructure(_drop, "Aseprite");

        var (files, _) = BatchImporter.Expand(new[] { _drop });

        Assert.Equal(5, files.Count);
    }

    // ---------- итог ----------

    [Fact]
    public void Summary_AndDetails_MentionSkippedFolders()
    {
        var result = new BatchResult("id", new List<BatchItemResult>(), 0, false)
        {
            SkippedFolders = new[]
            {
                new SkippedFolder(Path.Combine(_drop, "Aseprite"), "программа или игра (найдена папка Uninstall)"),
                new SkippedFolder(Path.Combine(_drop, "RimWorld"), "установщик (setup.exe рядом с data.bin)")
            }
        };

        var withFiles = result with { Total = 1, Items = new[] { new BatchItemResult("C:\\a.pdf", BatchItemStatus.Imported) } };

        Assert.Contains("пропущено папок: 2", withFiles.Summary());
        var lines = withFiles.DetailLines();
        Assert.Contains("Aseprite", lines[0]);
        Assert.Contains("Uninstall", lines[0]);
        Assert.Contains("пропущена", lines[0]);
    }

    [Fact]
    public async Task EndToEnd_GameFolderIsLeftAlone_LecturesAreImported()
    {
        var lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        lib.EnsureCreated();
        var db = new VortexDatabase(lib.DatabasePath);
        db.Initialize();
        var service = new ImportService(db, lib);
        var batch = new BatchImporter(service, lib, new DuplicateFinder(db, lib));

        var game = MakeStructure(_drop, "Cities Skylines");
        var (pdf, docx) = MakeLectures(_drop);

        var plan = await batch.AnalyzeAsync(new[] { _drop }, options: Default);
        var result = await batch.ImportAsync(plan, DuplicateHandling.Skip);

        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(1, result.SkippedFolders.Count);
        Assert.Contains("пропущено папок: 1", result.Summary());
        Assert.True(File.Exists(Path.Combine(game, "Cities.exe")));                       // игра на месте
        Assert.Equal(2, Directory.GetFiles(lib.LibraryDir, "*", SearchOption.AllDirectories).Length);
        Assert.Empty(Directory.GetFiles(lib.LibraryDir, "Cities*", SearchOption.AllDirectories));
    }

    // ---------- подозрительные папки: предупреждение, а не молчаливый импорт ----------

    [Fact]
    public void FolderWithTwoDlls_IsSuspicious_NotSkipped()
    {
        var tools = Path.Combine(_drop, "Tools");
        Touch(tools, "a.dll");
        Touch(tools, "b.dll");
        Touch(tools, "notes.txt");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Empty(result.SkippedFolders);
        Assert.Equal(3, result.Files.Count);                       // файлы пока в плане: решает пользователь
        var suspicious = Assert.Single(result.SuspiciousFolders);
        Assert.Equal(tools, suspicious.FolderPath);
        Assert.Contains("dll", suspicious.Reason);
        Assert.Equal(3, suspicious.Files.Count);
    }

    [Fact]
    public void FolderWithSingleExe_IsSuspicious()
    {
        var lab = Path.Combine(_drop, "Lab");
        Touch(lab, "lab3.exe");
        Touch(lab, "lab3.pdf");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Equal(lab, Assert.Single(result.SuspiciousFolders).FolderPath);
    }

    [Fact]
    public void LooseProgramFilesInDroppedRoot_AreNotSuspicious()
    {
        Touch(_drop, "setup.exe");
        Touch(_drop, "library.dll");
        Touch(_drop, "photo.jpg");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Empty(result.SuspiciousFolders);
        Assert.Equal(3, result.Files.Count);
    }

    [Fact]
    public void SuspiciousGroup_CollectsNestedFiles_IncludingPhotosInSubfolders()
    {
        // Папка с одной библиотекой и вложенными папками, в одной из них фотографии
        var tools = Path.Combine(_drop, "Tools");
        var dll = Touch(tools, "a.dll");
        var photo = Touch(Path.Combine(tools, "img"), "photo.jpg");
        var nestedExe = Touch(Path.Combine(tools, "img", "x"), "b.exe");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        var group = Assert.Single(result.SuspiciousFolders);   // вложенная папка с .exe не создаёт второй группы
        Assert.Equal(new[] { dll, nestedExe, photo }.OrderBy(x => x).ToArray(), group.Files.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void SuspicionIsOff_WhenSkippingProgramFoldersIsOff()
    {
        var tools = Path.Combine(_drop, "Tools");
        Touch(tools, "a.dll");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, new ImportOptions(true, SkipProgramFolders: false));

        Assert.Empty(result.SuspiciousFolders);
        Assert.Single(result.Files);
    }

    [Fact]
    public async Task ResolveSuspicious_Skip_RemovesTheirFiles_AndReportsTheFolders()
    {
        var lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        lib.EnsureCreated();
        var db = new VortexDatabase(lib.DatabasePath);
        db.Initialize();
        var batch = new BatchImporter(new ImportService(db, lib), lib, new DuplicateFinder(db, lib));

        var tools = Path.Combine(_drop, "Tools");
        Touch(tools, "a.dll");
        Touch(Path.Combine(tools, "img"), "photo.jpg", "photo");
        var (pdf, docx) = MakeLectures(_drop);

        var plan = await batch.AnalyzeAsync(new[] { _drop }, options: Default);
        var resolved = plan.ResolveSuspicious(SuspiciousHandling.Skip);

        Assert.Equal(4, plan.Files.Count);
        Assert.Equal(new[] { docx, pdf }.OrderBy(x => x).ToArray(), resolved.Files.OrderBy(x => x).ToArray());
        Assert.Empty(resolved.SuspiciousFolders);
        var skipped = Assert.Single(resolved.SkippedFolders);
        Assert.Equal(tools, skipped.FolderPath);
        Assert.Contains("по вашему решению", skipped.Reason);

        var result = await batch.ImportAsync(resolved, DuplicateHandling.Skip);

        Assert.Equal(2, result.ImportedCount);
        Assert.Contains("пропущено папок: 1", result.Summary());
    }

    [Fact]
    public async Task ResolveSuspicious_ImportAnyway_KeepsFiles()
    {
        var lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        lib.EnsureCreated();
        var db = new VortexDatabase(lib.DatabasePath);
        db.Initialize();
        var batch = new BatchImporter(new ImportService(db, lib), lib, new DuplicateFinder(db, lib));

        var tools = Path.Combine(_drop, "Tools");
        Touch(tools, "a.dll");
        Touch(Path.Combine(tools, "img"), "photo.jpg", "photo");

        var plan = await batch.AnalyzeAsync(new[] { _drop }, options: Default);
        var resolved = plan.ResolveSuspicious(SuspiciousHandling.ImportAnyway);

        Assert.Equal(2, resolved.Files.Count);
        Assert.Empty(resolved.SuspiciousFolders);
        Assert.Empty(resolved.SkippedFolders);

        var result = await batch.ImportAsync(resolved, DuplicateHandling.Skip);
        Assert.Equal(2, result.ImportedCount);       // .dll импортируется как обычный файл
    }

    [Fact]
    public async Task ResolveSuspicious_Skip_AlsoDropsDuplicatesOfSkippedFiles()
    {
        var lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        lib.EnsureCreated();
        var db = new VortexDatabase(lib.DatabasePath);
        db.Initialize();
        var service = new ImportService(db, lib);
        var batch = new BatchImporter(service, lib, new DuplicateFinder(db, lib));

        // Такой файл уже есть в библиотеке, поэтому в подозрительной папке он будет «дубликатом»
        var original = Touch(Path.Combine(_tmp, "elsewhere"), "photo.jpg", "same-content");
        await service.ImportAsync(original);
        var tools = Path.Combine(_drop, "Tools");
        Touch(tools, "a.dll");
        Touch(Path.Combine(tools, "img"), "copy.jpg", "same-content");

        var plan = await batch.AnalyzeAsync(new[] { _drop }, options: Default);
        Assert.Single(plan.Duplicates);

        var resolved = plan.ResolveSuspicious(SuspiciousHandling.Skip);

        Assert.Empty(resolved.Duplicates);          // пропущенный файл больше не мешает вопросом про дубликаты
        Assert.Empty(resolved.Files);
    }

    // ---------- замечания: ничего не пропускается молча ----------

    [Fact]
    public void SubfoldersOff_ExplainsWhatWasNotTouched()
    {
        Touch(_drop, "a.txt");
        Touch(Path.Combine(_drop, "Sub"), "b.txt");
        Touch(Path.Combine(_drop, "Other"), "c.txt");

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, new ImportOptions(IncludeSubfolders: false, SkipProgramFolders: true));

        var note = Assert.Single(result.Notes);
        Assert.Contains("Вложенных папок не тронуто: 2", note);
    }

    [Fact]
    public void HiddenAndSystemItems_AreCountedInNotes()
    {
        if (!OperatingSystem.IsWindows()) return;

        Touch(_drop, "visible.txt");
        var hidden = Touch(_drop, "Thumbs.db");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var result = BatchImporter.ExpandWithReport(new[] { _drop }, Default);

        Assert.Single(result.Files);
        Assert.Contains(result.Notes, n => n.Contains("Скрытых") && n.Contains("1"));
    }

    [Fact]
    public void Notes_AppearInDetails()
    {
        var result = new BatchResult("id", new List<BatchItemResult>(), 0, false)
        {
            Notes = new[] { "Вложенных папок не тронуто: 2" }
        };

        Assert.Contains("Вложенных папок не тронуто: 2", result.DetailLines());
    }
}