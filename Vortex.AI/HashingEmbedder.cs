using System.Security.Cryptography;
using System.Text;

namespace Vortex.AI;

/// <summary>
/// Замена настоящей модели для тестов и работы без модели. **Смысла не понимает**: вектор строится из самих слов
/// (слово и его трёхбуквенные куски попадают в «ячейки» вектора по хешу), поэтому тексты с общими словами
/// получаются близкими, а без общих слов почти ортогональными. Этого достаточно, чтобы проверять поиск,
/// порядок выдачи и конвейер, не запуская нейросеть.
/// Детерминирован: не использует string.GetHashCode (он меняется от запуска к запуску).
/// </summary>
public sealed class HashingEmbedder : IEmbedder
{
    public const int DefaultDimensions = 768;

    private const double WordWeight = 1.0;
    private const double TrigramWeight = 0.3;

    private readonly bool _supportImages;

    public HashingEmbedder(int dimensions = DefaultDimensions, bool supportImages = true)
    {
        if (dimensions < 8) throw new ArgumentOutOfRangeException(nameof(dimensions), "Нужно не меньше 8 измерений.");
        Dimensions = dimensions;
        _supportImages = supportImages;
    }

    public string ModelId => $"hashing-fake-v1-{Dimensions}";

    public int Dimensions { get; }

    public EmbedderCapabilities Capabilities
        => _supportImages ? EmbedderCapabilities.Text | EmbedderCapabilities.Image : EmbedderCapabilities.Text;

    public Task<float[]> EmbedTextAsync(
        string text, EmbeddingTask task = EmbeddingTask.Document, CancellationToken ct = default)
        => Run(ct, () => EmbedText(text));

    public Task<IReadOnlyList<float[]>> EmbedTextsAsync(
        IReadOnlyList<string> texts, EmbeddingTask task = EmbeddingTask.Document, CancellationToken ct = default)
        => Run<IReadOnlyList<float[]>>(ct, () =>
        {
            ArgumentNullException.ThrowIfNull(texts);
            var result = new List<float[]>(texts.Count);
            foreach (var text in texts)
            {
                ct.ThrowIfCancellationRequested();
                result.Add(EmbedText(text));
            }
            return result;
        });

    public Task<float[]> EmbedImageAsync(ReadOnlyMemory<byte> image, string mimeType, CancellationToken ct = default)
        => Run(ct, () =>
        {
            if (!_supportImages) throw new NotSupportedException("Эта модель не умеет изображения.");
            if (image.IsEmpty) throw new ArgumentException("Изображение пустое.", nameof(image));
            if (string.IsNullOrWhiteSpace(mimeType) || !mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Тип должен быть вида image/…", nameof(mimeType));

            return EmbedImage(image.Span);
        });

    /// <summary>Ошибки возвращаются через задачу (как у настоящих асинхронных методов), а не бросаются сразу.</summary>
    private static Task<T> Run<T>(CancellationToken ct, Func<T> work)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(work());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private float[] EmbedText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var vector = new float[Dimensions];
        var any = false;

        foreach (var token in Tokens(text))
        {
            any = true;
            Add(vector, token, WordWeight);

            if (token.Length >= 4)
            {
                for (var i = 0; i <= token.Length - 3; i++)
                    Add(vector, "#" + token.Substring(i, 3), TrigramWeight);
            }
        }

        if (!any) throw new ArgumentException("Текст не содержит букв или цифр.", nameof(text));

        return VectorMath.Normalize(vector);
    }

    /// <summary>Детерминированный «вектор по содержимому»: одинаковые байты дают одинаковый вектор, близости нет.</summary>
    private float[] EmbedImage(ReadOnlySpan<byte> bytes)
    {
        var digest = SHA256.HashData(bytes);
        var state = BitConverter.ToUInt64(digest, 0) | 1UL;

        var vector = new float[Dimensions];
        for (var i = 0; i < vector.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            vector[i] = ((int)(state >> 40) / (float)(1 << 23)) - 1f;   // примерно равномерно на [−1; 1)
        }

        return VectorMath.Normalize(vector);
    }

    private void Add(float[] vector, string key, double weight)
    {
        var hash = Fnv1a(key);
        hash ^= hash >> 33;
        var index = (int)(hash % (ulong)Dimensions);
        var sign = ((hash >> 63) & 1UL) == 0 ? 1f : -1f;
        vector[index] += sign * (float)weight;
    }

    private static IEnumerable<string> Tokens(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
        }

        if (sb.Length > 0) yield return sb.ToString();
    }

    private static ulong Fnv1a(string value)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in value)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash;
    }
}