namespace Vortex.Core.Settings;

public sealed class AppSettings
{
    public string? LibraryRoot { get; set; }

    /// <summary>
    /// Удалять ли оригинал после успешного импорта и проверки копии.
    /// По умолчанию выключено: оригинал остаётся на месте.
    /// </summary>
    public bool DeleteOriginalAfterImport { get; set; }

    /// <summary>Заходить ли во вложенные папки перетащенной папки.</summary>
    public bool ImportSubfolders { get; set; } = true;

    /// <summary>Пропускать ли целиком папки, похожие на программы, игры и проекты.</summary>
    public bool SkipProgramFolders { get; set; } = true;
}