using System.Globalization;
using Vortex.Core.Tags;

namespace Vortex.Core.Library;

/// <summary>Раскладка копий по папкам: Library\&lt;Тип&gt;\ГГГГ-ММ\.</summary>
public static class LibraryLayout
{
    /// <summary>
    /// Относительная подпапка для файла. Месяц берётся по дате изменения оригинала;
    /// если дата явно некорректна (слишком старая или из будущего), по текущему месяцу.
    /// </summary>
    public static string SubfolderFor(string fileName, DateTime modifiedUtc, DateTime nowUtc)
    {
        var folder = SystemTagger.Classify(fileName).FolderName;
        var date = IsPlausible(modifiedUtc, nowUtc) ? modifiedUtc.ToLocalTime() : nowUtc.ToLocalTime();
        return Path.Combine(folder, date.ToString("yyyy-MM", CultureInfo.InvariantCulture));
    }

    private static bool IsPlausible(DateTime modifiedUtc, DateTime nowUtc)
        => modifiedUtc.Year >= 1980 && modifiedUtc <= nowUtc.AddDays(1);
}