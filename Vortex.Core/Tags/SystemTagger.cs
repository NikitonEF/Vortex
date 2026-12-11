namespace Vortex.Core.Tags;

/// <summary>Категория файла: имя системного тега и имя физической папки (для L1.7b).</summary>
public sealed record FileCategory(string TagName, string FolderName);

/// <summary>Системные теги по расширению, размеру и дате.</summary>
public static class SystemTagger
{
    public const long SmallLimitBytes = 1L * 1024 * 1024;      // до 1 МБ: малый
    public const long LargeLimitBytes = 100L * 1024 * 1024;    // от 100 МБ: большой

    public static readonly FileCategory Other = new("Другое", "Прочее");

    private static readonly Dictionary<string, FileCategory> ByExtension = Build();

    private static Dictionary<string, FileCategory> Build()
    {
        var map = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);

        void Add(string tag, string folder, string extensions)
        {
            var category = new FileCategory(tag, folder);
            foreach (var ext in extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                map[ext] = category;
        }

        Add("Изображение", "Изображения", "jpg jpeg png gif bmp webp tif tiff heic heif svg ico avif");
        Add("Видео", "Видео", "mp4 mkv avi mov wmv webm flv m4v mpg mpeg");
        Add("Аудио", "Аудио", "mp3 wav flac ogg m4a aac wma opus");
        Add("Документ", "Документы", "pdf doc docx rtf odt txt md tex");
        Add("Таблица", "Таблицы", "xls xlsx ods csv tsv");
        Add("Презентация", "Презентации", "ppt pptx odp");
        Add("Архив", "Архивы", "zip rar 7z tar gz bz2 xz tgz iso");
        Add("Код", "Код", "cs py js ts java cpp c h hpp go rs php rb kt swift sql html css json xml yaml yml sh ps1 bat");
        Add("Книга", "Книги", "epub fb2 mobi djvu");
        Add("Программа", "Программы", "exe msi apk dmg");

        return map;
    }

    public static FileCategory Classify(string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.');
        return ext.Length > 0 && ByExtension.TryGetValue(ext, out var category) ? category : Other;
    }

    public static string SizeTag(long sizeBytes)
        => sizeBytes < SmallLimitBytes ? "Размер: малый"
         : sizeBytes < LargeLimitBytes ? "Размер: средний"
         : "Размер: большой";

    /// <summary>Тег года по дате изменения; для явно некорректных дат (1601, далёкое будущее) тега нет.</summary>
    public static string? YearTag(DateTime modifiedUtc)
    {
        var year = modifiedUtc.ToLocalTime().Year;
        return year >= 1980 && year <= DateTime.UtcNow.Year + 1 ? $"Год: {year}" : null;
    }

    public static IReadOnlyList<string> GetTagNames(string fileName, long sizeBytes, DateTime modifiedUtc)
    {
        var tags = new List<string> { Classify(fileName).TagName, SizeTag(sizeBytes) };
        var year = YearTag(modifiedUtc);
        if (year is not null) tags.Add(year);
        return tags;
    }
}