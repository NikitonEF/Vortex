using System.Diagnostics;
using System.Globalization;
using Vortex.AI;
using Xunit;

namespace Vortex.Tests;

public class LlamaServerOptionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vortex-llama-" + Guid.NewGuid().ToString("N"));

    public LlamaServerOptionsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private void Touch(params string[] names)
    {
        foreach (var name in names) File.WriteAllText(Path.Combine(_dir, name), "x");
    }

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        var i = args.ToList().IndexOf(flag);
        Assert.True(i >= 0 && i + 1 < args.Count, $"Нет флага {flag}");
        return args[i + 1];
    }

    // ---------- аргументы командной строки ----------

    [Fact]
    public void BuildArguments_HasTheSameFlagsAsTheManualLaunch()
    {
        var options = new LlamaServerOptions
        {
            ExecutablePath = @"C:\llama\llama-server.exe",
            ModelPath = @"C:\llama\embeddinggemma-2-Q8_0.gguf",
            MmprojPath = @"C:\llama\mmproj-embeddinggemma-2-Q8_0.gguf"
        };

        var args = options.BuildArguments(51234);

        Assert.Equal(@"C:\llama\embeddinggemma-2-Q8_0.gguf", ValueAfter(args, "-m"));
        Assert.Equal(@"C:\llama\mmproj-embeddinggemma-2-Q8_0.gguf", ValueAfter(args, "--mmproj"));
        Assert.Contains("--embedding", args);
        Assert.Equal("mean", ValueAfter(args, "--pooling"));
        Assert.Equal("4096", ValueAfter(args, "-c"));
        Assert.Equal("4096", ValueAfter(args, "-b"));
        Assert.Equal("4096", ValueAfter(args, "-ub"));
        Assert.Equal("999", ValueAfter(args, "-ngl"));
        Assert.Equal("51234", ValueAfter(args, "--port"));
    }

    [Fact]
    public void BuildArguments_UsesOneSlot_AndListensOnLoopbackOnly()
    {
        var options = new LlamaServerOptions { ExecutablePath = "x.exe", ModelPath = "m.gguf" };

        var args = options.BuildArguments(1000);

        Assert.Equal("1", ValueAfter(args, "--parallel"));       // весь контекст одному запросу
        Assert.Equal("127.0.0.1", ValueAfter(args, "--host"));   // сервер не виден из сети
    }

    [Fact]
    public void BuildArguments_WithoutMmproj_HasNoMmprojFlag()
    {
        var options = new LlamaServerOptions { ExecutablePath = "x.exe", ModelPath = "m.gguf" };

        Assert.DoesNotContain("--mmproj", options.BuildArguments(1000));
    }

    // ---------- поиск файлов в папке ----------

    [Fact]
    public void FromFolder_PrefersQ8_AndTheMatchingMmproj()
    {
        Touch("llama-server.exe",
            "embeddinggemma-2-BF16.gguf", "embeddinggemma-2-Q8_0.gguf",
            "mmproj-embeddinggemma-2-BF16.gguf", "mmproj-embeddinggemma-2-Q8_0.gguf");

        var options = LlamaServerOptions.FromFolder(_dir);

        Assert.Equal(Path.Combine(_dir, "llama-server.exe"), options.ExecutablePath);
        Assert.Equal(Path.Combine(_dir, "embeddinggemma-2-Q8_0.gguf"), options.ModelPath);
        Assert.Equal(Path.Combine(_dir, "mmproj-embeddinggemma-2-Q8_0.gguf"), options.MmprojPath);
    }

    [Fact]
    public void FromFolder_FallsBackToTheOnlyAvailableQuantization()
    {
        Touch("llama-server.exe", "embeddinggemma-2-BF16.gguf", "mmproj-embeddinggemma-2-BF16.gguf");

        var options = LlamaServerOptions.FromFolder(_dir);

        Assert.EndsWith("embeddinggemma-2-BF16.gguf", options.ModelPath);
        Assert.EndsWith("mmproj-embeddinggemma-2-BF16.gguf", options.MmprojPath);
    }

    [Fact]
    public void FromFolder_MmprojIsOptional()
    {
        Touch("llama-server.exe", "embeddinggemma-2-Q8_0.gguf");

        Assert.Null(LlamaServerOptions.FromFolder(_dir).MmprojPath);
    }

    [Fact]
    public void FromFolder_MissingServer_NamesTheMissingFile()
    {
        Touch("embeddinggemma-2-Q8_0.gguf");

        var ex = Assert.Throws<FileNotFoundException>(() => LlamaServerOptions.FromFolder(_dir));

        Assert.Contains("llama-server.exe", ex.Message);
    }

    [Fact]
    public void FromFolder_MissingModel_NamesTheMissingFile()
    {
        Touch("llama-server.exe", "mmproj-embeddinggemma-2-Q8_0.gguf");   // mmproj сам по себе моделью не считается

        var ex = Assert.Throws<FileNotFoundException>(() => LlamaServerOptions.FromFolder(_dir));

        Assert.Contains("embeddinggemma-2", ex.Message);
    }

    [Fact]
    public void FromFolder_MissingFolder_Throws()
        => Assert.Throws<DirectoryNotFoundException>(() => LlamaServerOptions.FromFolder(Path.Combine(_dir, "нет такой")));
}

/// <summary>
/// Жизненный цикл сервера проверяется на поддельном сервере (скрипт PowerShell), который отвечает на /health
/// кодом 503, а через заданное время 200, как настоящий llama-server. Нейросеть для этих тестов не нужна.
/// </summary>
public class LlamaServerHostTests : IDisposable
{
    private const string FakeServerScript = """
        param([int]$Port, [double]$Delay = 0, [string]$Mode = 'serve')
        [Console]::Error.WriteLine('fake: starting, mode=' + $Mode)
        [Console]::Out.WriteLine('fake: stdout line')
        if ($Mode -eq 'exit') { [Console]::Error.WriteLine('fatal: cannot load model'); exit 3 }
        $listener = New-Object System.Net.HttpListener
        $listener.Prefixes.Add('http://127.0.0.1:' + $Port + '/')
        $listener.Start()
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        while ($listener.IsListening) {
            $ctx = $listener.GetContext()
            $body = ''
            if ($ctx.Request.Url.AbsolutePath -eq '/health') {
                if ($clock.Elapsed.TotalSeconds -ge $Delay) { $ctx.Response.StatusCode = 200; $body = '{"status":"ok"}' }
                else { $ctx.Response.StatusCode = 503; $body = '{"status":"loading model"}' }
            } else { $ctx.Response.StatusCode = 404 }
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($body)
            $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            $ctx.Response.Close()
        }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vortex-host-" + Guid.NewGuid().ToString("N"));
    private readonly string _script;
    private readonly List<LlamaServerHost> _hosts = new();

    public LlamaServerHostTests()
    {
        Directory.CreateDirectory(_dir);
        _script = Path.Combine(_dir, "fake-server.ps1");
        File.WriteAllText(_script, FakeServerScript);
    }

    public void Dispose()
    {
        foreach (var host in _hosts)
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();   // на случай, если тест упал на полпути

        try { Directory.Delete(_dir, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private LlamaServerHost NewHost(string mode = "serve", double delaySeconds = 0, double timeoutSeconds = 40)
    {
        var options = new LlamaServerOptions
        {
            ExecutablePath = "powershell.exe",
            StartupTimeout = TimeSpan.FromSeconds(timeoutSeconds),
            PollInterval = TimeSpan.FromMilliseconds(100),
            ArgumentsFactory = port => new[]
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", _script,
                "-Port", port.ToString(), "-Delay", delaySeconds.ToString(CultureInfo.InvariantCulture), "-Mode", mode
            }
        };

        var host = new LlamaServerHost(options);
        _hosts.Add(host);
        return host;
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<int> HealthStatusAsync(Uri baseUri)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        using var response = await http.GetAsync(new Uri(baseUri, "health"));
        return (int)response.StatusCode;
    }

    [Fact]
    public async Task Start_WaitsForTheModel_ThenReportsReady()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost(delaySeconds: 1.5);

        var clock = Stopwatch.StartNew();
        await host.StartAsync();

        Assert.True(clock.Elapsed.TotalSeconds >= 1.4, "Сервер объявил себя готовым, пока «модель» ещё грузилась");
        Assert.Equal(ServerState.Running, host.State);
        Assert.True(host.IsRunning);
        Assert.Equal(200, await HealthStatusAsync(host.BaseUri!));
    }

    [Fact]
    public async Task Start_UsesAFreePort_OnLoopbackOnly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost();

        await host.StartAsync();

        Assert.Equal("127.0.0.1", host.BaseUri!.Host);
        Assert.True(host.BaseUri.Port > 1023);
    }

    [Fact]
    public async Task Start_WhenTheProcessExitsEarly_ExplainsWhy()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost(mode: "exit");

        var ex = await Assert.ThrowsAsync<EmbedderUnavailableException>(() => host.StartAsync());

        Assert.Contains("код 3", ex.Message);
        Assert.Contains("cannot load model", ex.Message);   // последние строки журнала сервера попали в сообщение
        Assert.Equal(ServerState.Failed, host.State);
        Assert.Null(host.BaseUri);
    }

    [Fact]
    public async Task Start_Timeout_KillsTheProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost(delaySeconds: 3600, timeoutSeconds: 3);

        await Assert.ThrowsAsync<EmbedderUnavailableException>(() => host.StartAsync());

        Assert.Equal(ServerState.Failed, host.State);
        Assert.NotNull(host.LastProcessId);
        Assert.False(IsAlive(host.LastProcessId!.Value));
    }

    [Fact]
    public async Task Stop_KillsTheProcess_AndForgetsTheAddress()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost();
        await host.StartAsync();
        var pid = host.LastProcessId!.Value;
        Assert.True(IsAlive(pid));

        await host.StopAsync();

        Assert.False(IsAlive(pid));
        Assert.Equal(ServerState.Stopped, host.State);
        Assert.Null(host.BaseUri);
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task DisposeAsync_KillsTheProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost();
        await host.StartAsync();
        var pid = host.LastProcessId!.Value;

        await host.DisposeAsync();

        Assert.False(IsAlive(pid));
    }

    [Fact]
    public async Task Cancelling_DuringStartup_KillsTheProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost(delaySeconds: 3600);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.StartAsync(cts.Token));

        Assert.NotNull(host.LastProcessId);
        Assert.False(IsAlive(host.LastProcessId!.Value));
    }

    [Fact]
    public async Task Restart_AfterStop_WorksOnANewProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost();
        await host.StartAsync();
        var firstPid = host.LastProcessId!.Value;
        await host.StopAsync();

        await host.StartAsync();

        Assert.True(host.IsRunning);
        Assert.NotEqual(firstPid, host.LastProcessId);
        Assert.False(IsAlive(firstPid));
    }

    [Fact]
    public async Task StartingTwice_WhileRunning_KeepsTheSameProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost();
        await host.StartAsync();
        var pid = host.LastProcessId;
        var uri = host.BaseUri;

        await host.StartAsync();

        Assert.Equal(pid, host.LastProcessId);
        Assert.Equal(uri, host.BaseUri);
    }

    [Fact]
    public async Task ServerOutput_IsCaptured_AndReportedThroughTheEvent()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = NewHost();
        var seen = new List<string>();
        host.LogLine += line => { lock (seen) seen.Add(line); };

        await host.StartAsync();
        for (var i = 0; i < 30 && !host.RecentLog.Any(l => l.Contains("stdout line")); i++)
            await Task.Delay(100);

        Assert.Contains(host.RecentLog, l => l.Contains("fake: starting"));      // вывод в stderr
        Assert.Contains(host.RecentLog, l => l.Contains("fake: stdout line"));   // вывод в stdout
        lock (seen) Assert.Contains(seen, l => l.Contains("fake: starting"));
    }

    [Fact]
    public async Task MissingExecutable_IsReportedClearly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = new LlamaServerHost(new LlamaServerOptions
        {
            ExecutablePath = Path.Combine(_dir, "нет-такого-сервера.exe"),
            ArgumentsFactory = _ => Array.Empty<string>()
        });
        _hosts.Add(host);

        var ex = await Assert.ThrowsAsync<EmbedderUnavailableException>(() => host.StartAsync());

        Assert.Contains("нет-такого-сервера.exe", ex.Message);
        Assert.Equal(ServerState.Failed, host.State);
    }

    /// <summary>
    /// Главное условие L2.2: процесса не остаётся, даже если приложение погибло. Гибель приложения система
    /// обрабатывает закрытием всех его описателей, поэтому достаточно проверить, что закрытие задачи убивает процесс.
    /// </summary>
    [Fact]
    public void ProcessJob_ClosingTheJob_KillsTheProcess_WithoutAnyExplicitKill()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var process = Process.Start(new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120" },
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        var job = ProcessJob.TryCreateAndAssign(process);
        Assert.NotNull(job);
        Assert.False(process.HasExited);                       // пока задача открыта, процесс жив

        job!.Dispose();                                        // то же, что делает система при гибели родителя

        Assert.True(process.WaitForExit(10_000), "Процесс пережил закрытие задачи");
    }

    [Fact]
    public void PortFinder_ReturnsUsablePorts()
    {
        var a = PortFinder.GetFreePort();
        var b = PortFinder.GetFreePort();

        Assert.InRange(a, 1024, 65535);
        Assert.InRange(b, 1024, 65535);

        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, a);
        listener.Start();   // порт действительно свободен: его можно занять
        listener.Stop();
    }
}