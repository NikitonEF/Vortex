using Vortex.Core.Files;
using Vortex.Core.Library;

namespace Vortex.Core.Import;

/// <summary>Что лежит в подозрительной папке: для решения «программа это или мои файлы».</summary>
public sealed record FolderContentSummary(int FileCount, long TotalBytes, string TypesText, IReadOnlyList<string> SampleNames)
{
    /// <summary>«14 файлов, 3,2 МБ (2 dll, 12 jpg)».</summary>
    public string Line => $"{FileCount} {DecisionDescriber.Plural(FileCount, "файл", "файла", "файлов")}, " +
                          $"{SizeFormat.Format(TotalBytes)} ({TypesText})";
}

/// <summary>Тексты для окна решений: содержимое подозрительной папки и сравнение двух дубликатов.</summary>
public static class DecisionDescriber
{
    public static FolderContentSummary Summarize(IReadOnlyList<string> files, int maxTypes = 4, int sampleCount = 4)
    {
        long total = 0;
        var byExtension = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            try { total += new FileInfo(file).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* размер неизвестен */ }

            var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
            if (ext.Length == 0) ext = "без расширения";
            byExtension[ext] = byExtension.GetValueOrDefault(ext) + 1;
        }

        var ordered = byExtension
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parts = ordered.Take(maxTypes).Select(kv => $"{kv.Value} {kv.Key}").ToList();
        var extra = ordered.Count - maxTypes;
        if (extra > 0) parts.Add($"ещё {extra} {Plural(extra, "тип", "типа", "типов")}");

        var samples = files
            .Select(Path.GetFileName)
            .OfType<string>()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Take(sampleCount)
            .ToList();

        return new FolderContentSummary(files.Count, total, parts.Count == 0 ? "—" : string.Join(", ", parts), samples);
    }

    /// <summary>
    /// Две строки для сравнения дубликата: новый файл и уже лежащая в библиотеке копия
    /// (где лежат, какого размера, когда изменены). Содержимое одинаково по определению, различается только контекст.
    /// </summary>
    public static (string NewLine, string ExistingLine) DescribeDuplicate(
        string newPath, DuplicateOf existing, LibraryPaths library)
    {
        var existingPath = Path.Combine(library.LibraryDir, existing.RelPath);
        return ($"Новый: {newPath} · {Facts(newPath)}",
                $"Уже в библиотеке: {existing.RelPath} · {Facts(existingPath)}");
    }

    private static string Facts(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "файл недоступен";
            return $"{SizeFormat.Format(info.Length)} · изменён {info.LastWriteTime:dd.MM.yyyy HH:mm}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "сведения недоступны";
        }
    }

    /// <summary>1 файл, 2 файла, 5 файлов.</summary>
    public static string Plural(int n, string one, string few, string many)
    {
        var mod100 = n % 100;
        var mod10 = n % 10;
        if (mod100 is >= 11 and <= 14) return many;
        return mod10 switch { 1 => one, >= 2 and <= 4 => few, _ => many };
    }
}