using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;

namespace Vortex.AI;

public enum ServerState
{
    Stopped,
    Starting,
    Running,
    Failed
}

/// <summary>
/// Запускает llama-server отдельным процессом, ждёт готовности модели (GET /health: 503 пока грузится, 200 когда готов)
/// и гарантированно останавливает. Процесс помещается в Windows Job Object, поэтому он не переживёт приложение
/// даже при аварийном завершении.
/// </summary>
public sealed class LlamaServerHost : IAsyncDisposable
{
    private const int MaxLogLines = 200;

    private readonly LlamaServerOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _logLock = new();
    private readonly Queue<string> _log = new();

    private Process? _process;
    private ProcessJob? _job;

    public LlamaServerHost(LlamaServerOptions options, HttpClient? http = null)
    {
        _options = options;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    }

    public ServerState State { get; private set; } = ServerState.Stopped;

    /// <summary>Адрес сервера, например http://127.0.0.1:53211/ (только когда State = Running).</summary>
    public Uri? BaseUri { get; private set; }

    public bool IsRunning => State == ServerState.Running && _process is { HasExited: false };

    /// <summary>Идентификатор последнего запущенного процесса (остаётся после остановки, для диагностики и тестов).</summary>
    public int? LastProcessId { get; private set; }

    /// <summary>Каждая строка вывода сервера (журнал загрузки, ошибки).</summary>
    public event Action<string>? LogLine;

    public IReadOnlyList<string> RecentLog
    {
        get { lock (_logLock) return _log.ToList(); }
    }

    /// <summary>Запускает сервер и ждёт, пока модель загрузится. Повторный вызов при работающем сервере ничего не делает.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (IsRunning) return;

            await StopCoreAsync();
            State = ServerState.Starting;
            BaseUri = null;
            lock (_logLock) _log.Clear();

            var port = _options.Port != 0 ? _options.Port : PortFinder.GetFreePort();
            var baseUri = new Uri($"http://{_options.Host}:{port}/");

            var process = CreateProcess(port);
            try
            {
                if (!process.Start()) throw new EmbedderUnavailableException("Не удалось запустить llama-server.");
            }
            catch (Win32Exception ex)
            {
                State = ServerState.Failed;
                process.Dispose();
                throw new EmbedderUnavailableException(
                    $"Не удалось запустить «{_options.ExecutablePath}»: {ex.Message}", ex);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            LastProcessId = process.Id;
            _job = ProcessJob.TryCreateAndAssign(process);

            try
            {
                await WaitUntilReadyAsync(process, baseUri, ct);
            }
            catch
            {
                await StopCoreAsync();
                State = ServerState.Failed;
                throw;
            }

            BaseUri = baseUri;
            State = ServerState.Running;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            State = ServerState.Stopped;
            BaseUri = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (_ownsHttp) _http.Dispose();
    }

    private Process CreateProcess(int port)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _options.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (Path.IsPathRooted(_options.ExecutablePath))
            startInfo.WorkingDirectory = Path.GetDirectoryName(_options.ExecutablePath)!;

        foreach (var argument in _options.BuildArguments(port))
            startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AddLog(e.Data);
        process.ErrorDataReceived += (_, e) => AddLog(e.Data);
        return process;
    }

    private async Task WaitUntilReadyAsync(Process process, Uri baseUri, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var healthUri = new Uri(baseUri, "health");

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                // Вывод процесса приходит событиями с задержкой: дожидаемся его конца, чтобы в сообщении были последние строки
                await Task.Run(() =>
                {
                    if (process.WaitForExit(2000)) process.WaitForExit();
                });

                throw new EmbedderUnavailableException(
                    $"llama-server завершился при запуске (код {process.ExitCode}).{LogTail()}");
            }

            try
            {
                using var response = await _http.GetAsync(healthUri, ct);

                if (response.StatusCode == HttpStatusCode.OK) return;

                if (response.StatusCode == HttpStatusCode.InternalServerError)
                    throw new EmbedderUnavailableException($"llama-server сообщил об ошибке загрузки модели.{LogTail()}");

                // 503: модель ещё загружается, ждём
            }
            catch (HttpRequestException)
            {
                // сервер ещё не открыл порт
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // запрос не уложился в таймаут, пробуем снова
            }

            if (clock.Elapsed > _options.StartupTimeout)
                throw new EmbedderUnavailableException(
                    $"llama-server не стал готов за {_options.StartupTimeout.TotalSeconds:0} с.{LogTail()}");

            await Task.Delay(_options.PollInterval, ct);
        }
    }

    /// <summary>Останавливает процесс (вместе с дочерними) и закрывает Job Object.</summary>
    private async Task StopCoreAsync()
    {
        var process = _process;
        var job = _job;
        _process = null;
        _job = null;

        if (process is not null)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { /* уже завершился */ }
            catch (Win32Exception) { /* завершается */ }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) { /* не дождались: Job Object добьёт */ }

            process.Dispose();
        }

        job?.Dispose();
    }

    private void AddLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;

        lock (_logLock)
        {
            _log.Enqueue(line);
            while (_log.Count > MaxLogLines) _log.Dequeue();
        }

        LogLine?.Invoke(line);
    }

    private string LogTail()
    {
        var tail = RecentLog.TakeLast(8).ToList();
        return tail.Count == 0 ? "" : "\nПоследние строки журнала сервера:\n" + string.Join("\n", tail);
    }
}