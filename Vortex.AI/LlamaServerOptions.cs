namespace Vortex.AI;

/// <summary>Параметры запуска llama-server для эмбеддингов.</summary>
public sealed record LlamaServerOptions
{
    /// <summary>Путь к llama-server.exe (или к другой программе: в тестах подставляется поддельный сервер).</summary>
    public required string ExecutablePath { get; init; }

    public string ModelPath { get; init; } = "";

    /// <summary>Файл mmproj: нужен для изображений. Без него сервер понимает только текст.</summary>
    public string? MmprojPath { get; init; }

    public int ContextSize { get; init; } = 4096;
    public int BatchSize { get; init; } = 4096;
    public int UBatchSize { get; init; } = 4096;

    /// <summary>Сколько слоёв модели отдать видеокарте (999: все).</summary>
    public int GpuLayers { get; init; } = 999;

    /// <summary>
    /// Число параллельных «слотов». Контекст делится между слотами поровну, поэтому один слот
    /// даёт каждому запросу весь контекст (4096 токенов), а не четвертинку.
    /// </summary>
    public int Parallel { get; init; } = 1;

    /// <summary>Слушаем только этот компьютер: сервер не должен быть виден из сети.</summary>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>0: выбрать свободный порт автоматически.</summary>
    public int Port { get; init; }

    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    public IReadOnlyList<string> ExtraArguments { get; init; } = Array.Empty<string>();

    /// <summary>Только для тестов: полностью заменяет аргументы командной строки.</summary>
    public Func<int, IReadOnlyList<string>>? ArgumentsFactory { get; init; }

    /// <summary>Аргументы командной строки llama-server (те же флаги, что и при ручном запуске на этапе 0).</summary>
    public IReadOnlyList<string> BuildArguments(int port)
    {
        if (ArgumentsFactory is not null) return ArgumentsFactory(port);

        var args = new List<string> { "-m", ModelPath };

        if (!string.IsNullOrWhiteSpace(MmprojPath))
        {
            args.Add("--mmproj");
            args.Add(MmprojPath);
        }

        args.AddRange(new[]
        {
            "--embedding",
            "--pooling", "mean",
            "-c", ContextSize.ToString(),
            "-b", BatchSize.ToString(),
            "-ub", UBatchSize.ToString(),
            "-ngl", GpuLayers.ToString(),
            "--parallel", Parallel.ToString(),
            "--host", Host,
            "--port", port.ToString()
        });

        args.AddRange(ExtraArguments);
        return args;
    }

    /// <summary>
    /// Находит всё нужное в одной папке: llama-server.exe, модель embeddinggemma-2 (предпочтительно Q8_0)
    /// и подходящий к ней mmproj (если есть). Если чего-то нет, понятное исключение.
    /// </summary>
    public static LlamaServerOptions FromFolder(string folder)
    {
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException($"Папка не найдена: {folder}");

        var exe = Path.Combine(folder, "llama-server.exe");
        if (!File.Exists(exe))
            throw new FileNotFoundException("В выбранной папке нет llama-server.exe.", exe);

        // Файлы mmproj начинаются с «mmproj-», поэтому под этот шаблон они не попадают
        var models = Directory.GetFiles(folder, "embeddinggemma-2-*.gguf")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var model = models.FirstOrDefault(f => Path.GetFileName(f).Contains("Q8_0", StringComparison.OrdinalIgnoreCase))
                    ?? models.FirstOrDefault();

        if (model is null)
            throw new FileNotFoundException("В выбранной папке нет модели embeddinggemma-2-*.gguf.", folder);

        var sameQuantization = Path.Combine(folder, "mmproj-" + Path.GetFileName(model));
        var mmproj = File.Exists(sameQuantization)
            ? sameQuantization
            : Directory.GetFiles(folder, "mmproj-embeddinggemma-2-*.gguf")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

        return new LlamaServerOptions { ExecutablePath = exe, ModelPath = model, MmprojPath = mmproj };
    }
}