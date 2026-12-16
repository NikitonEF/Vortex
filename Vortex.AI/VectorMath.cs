namespace Vortex.AI;

/// <summary>Арифметика над векторами. Накопление идёт в double, чтобы на длинных векторах не копились ошибки.</summary>
public static class VectorMath
{
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException($"Длины векторов не совпадают: {a.Length} и {b.Length}.");

        double sum = 0;
        for (var i = 0; i < a.Length; i++) sum += (double)a[i] * b[i];
        return (float)sum;
    }

    public static float Norm(ReadOnlySpan<float> v) => (float)Math.Sqrt(Dot(v, v));

    /// <summary>Новый вектор единичной длины. Нулевой вектор нормировать нельзя.</summary>
    public static float[] Normalize(ReadOnlySpan<float> v)
    {
        var norm = Norm(v);
        if (norm == 0 || float.IsNaN(norm) || float.IsInfinity(norm))
            throw new InvalidOperationException("Нулевой или некорректный вектор нельзя нормировать.");

        var result = new float[v.Length];
        for (var i = 0; i < v.Length; i++) result[i] = v[i] / norm;
        return result;
    }

    public static bool IsNormalized(ReadOnlySpan<float> v, float tolerance = 1e-4f)
        => Math.Abs(Norm(v) - 1f) <= tolerance;

    /// <summary>Косинус угла между векторами (от −1 до 1). Если один из векторов нулевой, 0.</summary>
    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var na = Norm(a);
        var nb = Norm(b);
        if (na == 0 || nb == 0) return 0;
        return Dot(a, b) / (na * nb);
    }
}