namespace Vortex.AI;

/// <summary>Что умеет превращать в вектор конкретная модель.</summary>
[Flags]
public enum EmbedderCapabilities
{
    None = 0,
    Text = 1,
    Image = 2,
    Audio = 4
}

/// <summary>
/// Для чего вектор. Модели поиска несимметричны: запрос и документ готовятся по-разному
/// (EmbeddingGemma использует разные приписки к тексту). Реализация сама знает, как.
/// </summary>
public enum EmbeddingTask
{
    /// <summary>Вектор содержимого файла или куска текста (то, что ищут).</summary>
    Document,

    /// <summary>Вектор поискового запроса (то, чем ищут).</summary>
    Query
}

/// <summary>Ошибка модели векторизации.</summary>
public class EmbedderException : Exception
{
    public EmbedderException(string message) : base(message) { }
    public EmbedderException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Модель сейчас недоступна (сервер не запущен, не отвечает, нет памяти). Это временная ошибка:
/// конвейер импорта не должен считать файл плохим, а должен отложить его и попробовать позже.
/// </summary>
public sealed class EmbedderUnavailableException : EmbedderException
{
    public EmbedderUnavailableException(string message) : base(message) { }
    public EmbedderUnavailableException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Превращает текст и изображения в векторы одинаковой длины, в которых близкие по смыслу вещи лежат рядом.
///
/// Договорённости, на которые опирается остальной код:
/// 1. Каждый возвращённый вектор имеет длину <see cref="Dimensions"/> и **единичную длину (нормирован)**.
///    Тогда косинусная близость равна скалярному произведению.
/// 2. Пустой текст (или без букв и цифр) недопустим: бросается ArgumentException. Такие куски не должны попадать в модель.
/// 3. Одна и та же модель с одним и тем же входом даёт один и тот же вектор.
/// 4. Если модель недоступна временно, бросается <see cref="EmbedderUnavailableException"/>;
///    все прочие сбои это <see cref="EmbedderException"/>.
/// 5. Векторы разных моделей несравнимы: вместе с вектором хранится <see cref="ModelId"/>.
/// </summary>
public interface IEmbedder
{
    /// <summary>Идентификатор модели. Хранится рядом с каждым вектором, чтобы при смене модели знать, что пересчитывать.</summary>
    string ModelId { get; }

    /// <summary>Длина вектора (для EmbeddingGemma 768).</summary>
    int Dimensions { get; }

    EmbedderCapabilities Capabilities { get; }

    Task<float[]> EmbedTextAsync(
        string text, EmbeddingTask task = EmbeddingTask.Document, CancellationToken ct = default);

    /// <summary>Пакетная векторизация (быстрее, чем по одному). Порядок результатов совпадает с порядком входа.</summary>
    Task<IReadOnlyList<float[]>> EmbedTextsAsync(
        IReadOnlyList<string> texts, EmbeddingTask task = EmbeddingTask.Document, CancellationToken ct = default);

    /// <summary>Вектор изображения. Если модель не умеет изображения, бросается NotSupportedException.</summary>
    Task<float[]> EmbedImageAsync(
        ReadOnlyMemory<byte> image, string mimeType, CancellationToken ct = default);
}