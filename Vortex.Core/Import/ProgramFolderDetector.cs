using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Vortex.Core.Tags;

namespace Vortex.Core.Import;

public sealed record FolderVerdict(bool IsProgram, string Reason)
{
    public static readonly FolderVerdict No = new(false, "");
}

/// <summary>
/// Определяет, что папка это программа, игра, проект или раздача с торрента, которую не нужно раскладывать
/// на отдельные файлы. Папка оценивается только по именам на своём верхнем уровне (содержимое не читается).
/// Принцип: при сомнении пропускать. Признаки заданы списками ниже и пополняются без правки логики.
/// </summary>
public static class ProgramFolderDetector
{
    // A. Проект
    private static readonly string[] ProjectFolders =
        { ".git", ".svn", ".hg", "node_modules", ".vs", ".idea", "__pycache__", "venv", ".venv" };

    private static readonly string[] ProjectFiles =
        { "*.sln", "*.csproj", "package.json", "pom.xml", "Cargo.toml", "CMakeLists.txt", "pyproject.toml" };

    // B. Установленная программа или игра
    private static readonly string[] ProgramFiles =
    {
        "unins*.exe", "unins*.dat", "steam_api*.dll", "steam_appid.txt", "steam_emu.ini",
        "UnityPlayer.dll", "UnityCrashHandler*.exe", "*crashpad_handler.exe", "autorun.inf"
    };

    private static readonly string[] ProgramFolders = { "Uninstall", "Redist", "_CommonRedist", "MonoBleedingEdge" };

    // C. Пакет установщика
    private static readonly string[] InstallerExecutables = { "setup.exe", "install.exe", "installer.exe" };
    private static readonly string[] InstallerPayload = { "*.bin", "*.cab", "*.lst", "*.msi" };

    // E. Раздача с торрентов: имена сайтов и групп в служебных файлах (текст, ярлыки, nfo)
    private static readonly string[] ReleaseTags =
    {
        "igg-games", "pcgamestorrents", "onehack", "igruha", "fitgirl", "elamigos",
        "gog-games", "steamunlocked", "skidrow", "razor1911", "repack"
    };

    private static readonly string[] ReleaseTagExtensions =
        { ".txt", ".nfo", ".url", ".com", ".html", ".htm", ".diz", ".lnk", ".exe" };

    private static readonly ConcurrentDictionary<string, Regex> Patterns = new();

    /// <summary>
    /// fileNames и folderNames: имена (не пути) на верхнем уровне папки.
    /// isRoot: папка перетащена пользователем напрямую (а не найдена внутри другой папки).
    /// </summary>
    public static FolderVerdict Evaluate(
        IReadOnlyCollection<string> fileNames, IReadOnlyCollection<string> folderNames, bool isRoot)
    {
        // A. Проект
        var hit = folderNames.FirstOrDefault(n => NameIn(ProjectFolders, n));
        if (hit is not null) return Yes($"проект (найдена папка {hit})");

        hit = fileNames.FirstOrDefault(n => MatchesAny(ProjectFiles, n));
        if (hit is not null) return Yes($"проект (найден файл {hit})");

        // B. Установленная программа или игра
        hit = fileNames.FirstOrDefault(n => MatchesAny(ProgramFiles, n));
        if (hit is not null) return Yes($"программа или игра (найден файл {hit})");

        hit = folderNames.FirstOrDefault(n => NameIn(ProgramFolders, n));
        if (hit is not null) return Yes($"программа или игра (найдена папка {hit})");

        var hasExe = fileNames.Any(IsExe);

        if (hasExe)
        {
            var dataFolder = folderNames.FirstOrDefault(n => n.EndsWith("_Data", StringComparison.OrdinalIgnoreCase));
            if (dataFolder is not null) return Yes($"игра (папка {dataFolder} и .exe)");
        }

        if (folderNames.Any(n => n.Equals("Engine", StringComparison.OrdinalIgnoreCase)))
        {
            var manifest = fileNames.FirstOrDefault(n => Matches("Manifest_*.txt", n));
            if (hasExe || manifest is not null) return Yes("игра на Unreal (папка Engine)");
        }

        // E. Раздача с торрента
        hit = fileNames.FirstOrDefault(IsReleaseFile);
        if (hit is not null) return Yes($"раздача с торрента (найден файл {hit})");

        if (fileNames.Any(n => n.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
            && folderNames.Any(n => n.Equals("game", StringComparison.OrdinalIgnoreCase)))
            return Yes("раздача с торрента (ярлыки .url и папка game)");

        // Слабые признаки. Для папки, которую пользователь перетащил сам, они действуют только если
        // на верхнем уровне нет его личных файлов: иначе обычная папка загрузок с одним установщиком пропала бы целиком.
        if (!isRoot || !fileNames.Any(IsUserContent))
        {
            // C. Установщик
            var setup = fileNames.FirstOrDefault(n => NameIn(InstallerExecutables, n));
            if (setup is not null)
            {
                var payload = fileNames.FirstOrDefault(n => MatchesAny(InstallerPayload, n));
                if (payload is not null) return Yes($"установщик ({setup} рядом с {payload})");
            }

            // D. Много исполняемых файлов
            if (fileNames.Count(IsExe) >= 2) return Yes("программа (несколько .exe в папке)");

            // F. Несколько библиотек рядом (типично для портативных программ: Ryujinx и подобные)
            if (fileNames.Count(n => n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) >= 3)
                return Yes("программа (несколько библиотек .dll в папке)");
        }

        return FolderVerdict.No;
    }

    private static readonly string[] ProgramExtensions =
        { ".exe", ".dll", ".ocx", ".sys", ".so", ".dylib", ".pak", ".pck" };

    /// <summary>
    /// Слабое подозрение: в папке есть программные файлы (.exe, .dll …), но уверенности, что это программа, нет.
    /// Возвращает описание для предупреждения или null.
    /// </summary>
    public static string? Suspicion(IReadOnlyCollection<string> fileNames)
    {
        var groups = fileNames
            .Select(n => Path.GetExtension(n).ToLowerInvariant())
            .Where(e => ProgramExtensions.Contains(e))
            .GroupBy(e => e)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Count()} × {g.Key}")
            .ToList();

        return groups.Count == 0 ? null : "найдены программные файлы: " + string.Join(", ", groups);
    }

    private static FolderVerdict Yes(string reason) => new(true, reason);

    private static bool NameIn(string[] names, string name)
        => names.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool IsExe(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsReleaseFile(string name)
    {
        var ext = Path.GetExtension(name);
        if (!ReleaseTagExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase))) return false;
        return ReleaseTags.Any(tag => name.Contains(tag, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Личные файлы пользователя: картинки, видео, аудио, таблицы, презентации, книги, pdf и документы Office.</summary>
    private static bool IsUserContent(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext is ".pdf" or ".doc" or ".docx" or ".odt" or ".rtf") return true;

        return SystemTagger.Classify(name).TagName is
            "Изображение" or "Видео" or "Аудио" or "Таблица" or "Презентация" or "Книга";
    }

    private static bool MatchesAny(string[] patterns, string name) => patterns.Any(p => Matches(p, name));

    /// <summary>Сопоставление с шаблоном, где * означает любые символы. Регистр не важен.</summary>
    private static bool Matches(string pattern, string name)
    {
        var regex = Patterns.GetOrAdd(pattern, p =>
            new Regex("^" + Regex.Escape(p).Replace("\\*", ".*") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled));
        return regex.IsMatch(name);
    }
}