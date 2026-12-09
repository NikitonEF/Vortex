namespace Vortex.Core.Library;

public sealed class LibraryCheckResult
{
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool IsOk => Errors.Count == 0;
}

public static class LibraryValidator
{
    public const long MinFreeBytes = 2L * 1024 * 1024 * 1024;           // модели + запас
    public const long RecommendedFreeBytes = 10L * 1024 * 1024 * 1024;

    private static readonly string[] SyncMarkers =
    {
        "onedrive", "dropbox", "google drive", "googledrive",
        "yandex.disk", "yandexdisk", "яндекс.диск", "icloud"
    };

    public static bool IsInsideSyncedFolder(string path)
    {
        var full = Path.GetFullPath(path);
        var segments = full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var s = segment.ToLowerInvariant();
            if (SyncMarkers.Any(m => s.Contains(m))) return true;
        }
        return false;
    }

    /// <summary>
    /// Проверяет путь. Побочный эффект: создаёт папку, если её нет (иначе не проверить запись).
    /// freeSpaceProvider нужен для тестов.
    /// </summary>
    public static LibraryCheckResult Validate(string path, Func<string, long?>? freeSpaceProvider = null)
    {
        var result = new LibraryCheckResult();

        if (string.IsNullOrWhiteSpace(path))
        {
            result.Errors.Add("Укажите папку.");
            return result;
        }

        if (!Path.IsPathRooted(path))
        {
            result.Errors.Add("Укажите полный путь, например D:\\Vortex.");
            return result;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            result.Errors.Add("Некорректный путь.");
            return result;
        }

        var root = Path.GetPathRoot(full);
        if (root is null || !Directory.Exists(root))
        {
            result.Errors.Add("Диск не найден.");
            return result;
        }

        try
        {
            Directory.CreateDirectory(full);
            var probe = Path.Combine(full, ".vortex-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Errors.Add("В эту папку нельзя записывать. Выберите другую.");
            return result;
        }
        
        try
        {
            var target = LibraryPaths.ResolveRoot(full);
            if (Directory.Exists(target)
                && !new LibraryPaths(target).Exists
                && Directory.EnumerateFileSystemEntries(target).Any())
            {
                result.Warnings.Add($"Папка {target} уже существует и содержит другие файлы. " +
                                    "Vortex добавит в неё Library и .vortex.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        
        var free = (freeSpaceProvider ?? GetFreeSpace)(full);
        if (free is long f)
        {
            if (f < MinFreeBytes)
                result.Errors.Add($"Недостаточно места: свободно {FormatGb(f)}, нужно не менее 2 ГБ.");
            else if (f < RecommendedFreeBytes)
                result.Warnings.Add($"Мало свободного места: {FormatGb(f)}. Библиотека будет расти.");
        }

        if (IsInsideSyncedFolder(full))
        {
            result.Warnings.Add(
                "Папка похожа на синхронизируемую (OneDrive, Dropbox и т. п.). " +
                "Синхронизация может повредить базу данных. Лучше выбрать папку вне облака.");
        }

        return result;
    }

    private static long? GetFreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return root is null ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string FormatGb(long bytes) => $"{bytes / 1024d / 1024 / 1024:F1} ГБ";
}