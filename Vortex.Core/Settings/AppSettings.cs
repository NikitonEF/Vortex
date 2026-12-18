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

    /// <summary>
    /// Спрашивать по каждой подозрительной папке и каждому дубликату отдельно (подробный список с галочками).
    /// Выключено: один короткий вопрос на весь пакет.
    /// </summary>
    public bool AskEachTime { get; set; }

    /// <summary>Папка с llama-server.exe и моделями (временная настройка до автоматической докачки моделей, шаг L2.4).</summary>
    public string? AiFolder { get; set; }
}