using Vortex.AI;
using Xunit;

namespace Vortex.Tests;

public class VectorMathTests
{
    [Fact]
    public void Normalize_GivesUnitLength()
    {
        var v = VectorMath.Normalize(new[] { 3f, 4f });

        Assert.Equal(0.6, v[0], 5);
        Assert.Equal(0.8, v[1], 5);
        Assert.True(VectorMath.IsNormalized(v));
    }

    [Fact]
    public void Normalize_ZeroVector_IsRejected()
        => Assert.Throws<InvalidOperationException>(() => VectorMath.Normalize(new[] { 0f, 0f, 0f }));

    [Fact]
    public void Dot_OfOrthogonalVectors_IsZero()
        => Assert.Equal(0.0, VectorMath.Dot(new[] { 1f, 0f }, new[] { 0f, 1f }), 6);

    [Fact]
    public void Cosine_OfSameDirection_IsOne_AndOfOpposite_IsMinusOne()
    {
        Assert.Equal(1.0, VectorMath.Cosine(new[] { 2f, 2f }, new[] { 5f, 5f }), 5);
        Assert.Equal(-1.0, VectorMath.Cosine(new[] { 1f, 2f }, new[] { -1f, -2f }), 5);
    }

    [Fact]
    public void Cosine_WithZeroVector_IsZero()
        => Assert.Equal(0f, VectorMath.Cosine(new[] { 0f, 0f }, new[] { 1f, 1f }));

    [Fact]
    public void Dot_WithDifferentLengths_Throws()
        => Assert.Throws<ArgumentException>(() => VectorMath.Dot(new[] { 1f }, new[] { 1f, 2f }));
}

public class EmbedderTests
{
    private readonly IEmbedder _embedder = new HashingEmbedder();

    private static float Cos(float[] a, float[] b) => VectorMath.Cosine(a, b);

    [Fact]
    public async Task Vector_HasTheDeclaredLength_AndIsNormalized()
    {
        var v = await _embedder.EmbedTextAsync("Лабораторная работа по физике");

        Assert.Equal(768, v.Length);
        Assert.Equal(_embedder.Dimensions, v.Length);
        Assert.True(VectorMath.IsNormalized(v));
    }

    [Fact]
    public async Task SameText_GivesSameVector_EvenFromAnotherInstance()
    {
        var a = await new HashingEmbedder().EmbedTextAsync("one two three");
        var b = await new HashingEmbedder().EmbedTextAsync("one two three");

        Assert.Equal(a, b);
    }

    [Fact]
    public async Task CaseAndPunctuation_DoNotMatter()
    {
        var a = await _embedder.EmbedTextAsync("Привет, Мир!");
        var b = await _embedder.EmbedTextAsync("привет мир");

        Assert.Equal(1.0, Cos(a, b), 5);
    }

    [Fact]
    public async Task TextsWithSharedWords_AreCloserThanUnrelatedOnes()
    {
        var query = await _embedder.EmbedTextAsync("лабораторная работа по физике", EmbeddingTask.Query);
        var related = await _embedder.EmbedTextAsync("отчёт по лабораторной работе по физике за семестр");
        var unrelated = await _embedder.EmbedTextAsync("рецепт борща со сметаной и чесноком");

        Assert.True(Cos(query, related) > 0.4f);
        Assert.True(Cos(query, unrelated) < 0.15f);
        Assert.True(Cos(query, related) > Cos(query, unrelated));
    }

    [Fact]
    public async Task EnglishTexts_WorkToo_AndDifferentLanguagesDoNotMix()
    {
        var a = await _embedder.EmbedTextAsync("lecture notes on thermodynamics");
        var b = await _embedder.EmbedTextAsync("thermodynamics lecture slides");
        var ru = await _embedder.EmbedTextAsync("лабораторная работа по физике");

        Assert.True(Cos(a, b) > 0.4f);
        Assert.True(Cos(a, ru) < 0.15f);   // заменитель не понимает смысл: без общих слов близости нет
    }

    [Fact]
    public async Task Batch_EqualsEmbeddingOneByOne_InTheSameOrder()
    {
        var texts = new[] { "первый текст", "second text", "третий" };

        var batch = await _embedder.EmbedTextsAsync(texts);

        Assert.Equal(3, batch.Count);
        for (var i = 0; i < texts.Length; i++)
            Assert.Equal(await _embedder.EmbedTextAsync(texts[i]), batch[i]);
    }

    [Fact]
    public async Task EmptyBatch_GivesEmptyResult()
        => Assert.Empty(await _embedder.EmbedTextsAsync(Array.Empty<string>()));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!! ... ---")]
    public async Task TextWithoutLettersOrDigits_IsRejected(string text)
        => await Assert.ThrowsAsync<ArgumentException>(() => _embedder.EmbedTextAsync(text));

    [Fact]
    public async Task OneBadTextInABatch_FailsTheBatch()
        => await Assert.ThrowsAsync<ArgumentException>(
            () => _embedder.EmbedTextsAsync(new[] { "нормальный текст", "  " }));

    [Fact]
    public async Task Cancelled_Token_StopsTheCall()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => _embedder.EmbedTextAsync("текст", ct: cts.Token));
    }

    [Fact]
    public void CustomDimensions_AreRespected_AndIdentifyTheModel()
    {
        var small = new HashingEmbedder(dimensions: 64);

        Assert.Equal(64, small.Dimensions);
        Assert.Contains("64", small.ModelId);
        Assert.NotEqual(_embedder.ModelId, small.ModelId);   // векторы разных размерностей несравнимы
    }

    [Fact]
    public async Task Image_SameBytes_SameVector_DifferentBytes_DifferentVector()
    {
        var a = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        var b = new byte[] { 9, 8, 7, 6, 5, 4, 3, 2, 1 };

        var va1 = await _embedder.EmbedImageAsync(a, "image/png");
        var va2 = await _embedder.EmbedImageAsync(a, "image/png");
        var vb = await _embedder.EmbedImageAsync(b, "image/png");

        Assert.Equal(va1, va2);
        Assert.NotEqual(va1, vb);
        Assert.True(VectorMath.IsNormalized(va1));
        Assert.Equal(768, va1.Length);
    }

    [Fact]
    public async Task Image_WrongArguments_AreRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _embedder.EmbedImageAsync(ReadOnlyMemory<byte>.Empty, "image/png"));
        await Assert.ThrowsAsync<ArgumentException>(() => _embedder.EmbedImageAsync(new byte[] { 1 }, "text/plain"));
    }

    [Fact]
    public async Task TextOnlyEmbedder_ReportsItAndRefusesImages()
    {
        IEmbedder textOnly = new HashingEmbedder(supportImages: false);

        Assert.Equal(EmbedderCapabilities.Text, textOnly.Capabilities);
        await Assert.ThrowsAsync<NotSupportedException>(() => textOnly.EmbedImageAsync(new byte[] { 1 }, "image/png"));
    }

    [Fact]
    public void Capabilities_OfTheDefaultEmbedder_IncludeTextAndImages()
    {
        Assert.True(_embedder.Capabilities.HasFlag(EmbedderCapabilities.Text));
        Assert.True(_embedder.Capabilities.HasFlag(EmbedderCapabilities.Image));
        Assert.False(_embedder.Capabilities.HasFlag(EmbedderCapabilities.Audio));
    }

    [Fact]
    public void UnavailableError_IsATypeOfEmbedderError()
    {
        var ex = new EmbedderUnavailableException("сервер не отвечает");

        Assert.IsAssignableFrom<EmbedderException>(ex);
    }
}