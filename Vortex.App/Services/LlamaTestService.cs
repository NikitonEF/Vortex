using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Vortex.App.Services;

public class LlamaTestService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private const string Url = "http://127.0.0.1:8080/v1/embeddings";

    // Поставь сюда путь к картинке, где понятно, что на ней изображено
    private static readonly string ImageFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "VortexTest");

    public async Task RunTestAsync()
    {
        try
        {
            await TextTestAsync();
            await ImageTestAsync();
        }
        catch (Exception ex)
        {
            Log($"ОШИБКА: {ex.Message}");
        }
    }

    private async Task TextTestAsync()
    {
        var ru = await EmbedTextAsync("Теория графов и бинарные деревья поиска");
        var en = await EmbedTextAsync("Graph theory and binary search trees");
        var other = await EmbedTextAsync("Рецепт борща со свёклой и капустой");

        Log($"Размерность: {ru.Length}");
        Log($"ru vs en (перевод):    {Cos(ru, en):F4}");
        Log($"ru vs борщ (контроль): {Cos(ru, other):F4}");
    }

    private async Task ImageTestAsync()
    {
        Directory.CreateDirectory(ImageFolder);

        var allowed = new[] { ".jpg", ".jpeg", ".png", ".webp" };
        var files = Directory.GetFiles(ImageFolder)
            .Where(f => allowed.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .ToArray();

        if (files.Length == 0)
        {
            Log($"В папке {ImageFolder} нет картинок. Положи туда 3-6 разных и запусти снова.");
            return;
        }

        var images = new List<(string Name, float[] Vec)>();
        foreach (var f in files)
        {
            images.Add((Path.GetFileName(f), await EmbedImageAsync(f)));
            Log($"Картинка {Path.GetFileName(f)}: вектор получен");
        }

        // Подгони запросы под свои картинки
        string[] queries =
        {
        "linux", "miku", "cat", "meme", "Le Pen", 

        };

        foreach (var q in queries)
        {
            var qv = await EmbedTextAsync(q);
            var ranking = images
                .Select(i => (i.Name, Score: Cos(qv, i.Vec)))
                .OrderByDescending(x => x.Score)
                .Select(x => $"{x.Name} {x.Score:F3}");

            Log($"«{q}» → {string.Join(" | ", ranking)}");
        }
    }

    private Task<float[]> EmbedTextAsync(string text) => PostAsync(new { input = text });

    private async Task<float[]> EmbedImageAsync(string path)
    {
        var mime = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "image/jpeg"
        };
        var b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(path));

        var payload = new
        {
            input = new object[]
            {
                new
                {
                    content = new object[]
                    {
                        new { type = "image_url", image_url = new { url = $"data:{mime};base64,{b64}" } }
                    }
                }
            }
        };
        return await PostAsync(payload);
    }

    private async Task<float[]> PostAsync(object payload)
    {
        var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _http.PostAsync(Url, body);
        var json = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
            throw new Exception($"HTTP {(int)response.StatusCode}: {json}");

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data")[0].GetProperty("embedding")
            .EnumerateArray().Select(x => x.GetSingle()).ToArray();
    }

    private static double Cos(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private static void Log(string s) => System.Diagnostics.Debug.WriteLine("[spike] " + s);
}