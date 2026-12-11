namespace Vortex.Core.Settings;

public sealed class AppSettings
{
    public string? LibraryRoot { get; set; }

    /// <summary>
    /// Удалять ли оригинал после успешного импорта и проверки копии.
    /// По умолчанию выключено: оригинал остаётся на месте.
    /// </summary>
    public bool DeleteOriginalAfterImport { get; set; }
}