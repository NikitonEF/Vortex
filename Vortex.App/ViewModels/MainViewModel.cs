using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using Vortex.AI;
using Vortex.Core.Files;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Core.Search;
using Vortex.Core.Settings;

namespace Vortex.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly ImportService? _service;
    private readonly BatchImporter? _batch;
    private readonly FileRepository? _repo;
    private readonly TagIndexLoader? _indexLoader;
    private readonly SearchLog? _searchLog;
    private readonly IntegrityChecker? _integrity;
    private LlamaServerHost? _ai;
    private CancellationTokenSource? _aiStartCts;
    private readonly LibraryPaths? _libraryPaths;
    private readonly JsonSettingsStore? _store;
    private readonly AppSettings? _settings;

    private CancellationTokenSource? _cts;
    private string? _lastBatchId;
    private BatchPlan? _pendingPlan;   // ждём решения пользователя (подозрительные папки или дубликаты)
    private string _progressLabel = "Файл";
    private int _loadVersion;          // чтобы запоздавший ответ на старый клик не перезаписал свежий
    private bool _suppressTagChange;   // при программной смене выбора не перезагружать список
    private long? _selectedTagId;      // какой тег выбран на самом деле (сам список при поиске может его не содержать)
    private TagIndex? _tagIndex;       // деревья тегов в памяти
    private TagSearchResult? _lastSearch;          // результат последнего поиска, введённого пользователем
    private CancellationTokenSource? _logDelay;    // пауза перед записью поиска в журнал
    private const int SearchLogDelayMs = 800;
    private IReadOnlyList<TagListItem> _allTagItems = Array.Empty<TagListItem>();

    [ObservableProperty] private string _libraryText = "";
    [ObservableProperty] private string _statusText = "Перетащите файлы или папки в это окно";
    [ObservableProperty] private string _detailsText = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private bool _deleteOriginals;
    [ObservableProperty] private bool _importSubfolders = true;
    [ObservableProperty] private bool _skipProgramFolders = true;
    [ObservableProperty] private bool _hasPendingDuplicates;
    [ObservableProperty] private bool _hasPendingSuspicious;
    [ObservableProperty] private bool _askEachTime;
    [ObservableProperty] private string _aiFolder = "";
    [ObservableProperty] private string _aiStatusText = "ИИ-сервер не запущен";
    [ObservableProperty] private bool _isAiRunning;
    [ObservableProperty] private bool _isAiBusy;
    [ObservableProperty] private bool _verifyContent;   // пересчитывать SHA-256 при проверке библиотеки (долго)
    [ObservableProperty] private bool _hasSuspiciousList;
    [ObservableProperty] private bool _hasDuplicateList;
    [ObservableProperty] private IReadOnlyList<DecisionItem> _suspiciousItems = Array.Empty<DecisionItem>();
    [ObservableProperty] private IReadOnlyList<DecisionItem> _duplicateItems = Array.Empty<DecisionItem>();
    [ObservableProperty] private string _suspiciousPromptText = "";
    [ObservableProperty] private string _duplicatePromptText = "";

    [ObservableProperty] private IReadOnlyList<TagListItem> _tags = Array.Empty<TagListItem>();
    [ObservableProperty] private TagListItem? _selectedTag;
    [ObservableProperty] private IReadOnlyList<FileListItem> _files = Array.Empty<FileListItem>();
    [ObservableProperty] private string _filesCountText = "";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _searchInfoText = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    private bool _canUndo;

    /// <summary>Для дизайнера и предпросмотра XAML.</summary>
    public MainViewModel()
    {
        LibraryText = "Библиотека: (предпросмотр)";
    }

    public MainViewModel(
        string libraryRoot, ImportService service, BatchImporter batch, FileRepository repo,
        TagIndexLoader indexLoader, SearchLog searchLog, IntegrityChecker integrity,
        JsonSettingsStore store, AppSettings settings)
    {
        _service = service;
        _batch = batch;
        _repo = repo;
        _indexLoader = indexLoader;
        _searchLog = searchLog;
        _integrity = integrity;
        _libraryPaths = new LibraryPaths(libraryRoot);
        _store = store;
        _settings = settings;

        LibraryText = $"Библиотека: {libraryRoot}";
        // Без уведомлений: незачем сразу перезаписывать настройки
        _deleteOriginals = settings.DeleteOriginalAfterImport;
        _importSubfolders = settings.ImportSubfolders;
        _skipProgramFolders = settings.SkipProgramFolders;
        _askEachTime = settings.AskEachTime;
        _aiFolder = settings.AiFolder ?? "";
    }

    partial void OnDeleteOriginalsChanged(bool value) => SaveSettings(x => x.DeleteOriginalAfterImport = value);

    partial void OnImportSubfoldersChanged(bool value) => SaveSettings(x => x.ImportSubfolders = value);

    partial void OnSkipProgramFoldersChanged(bool value) => SaveSettings(x => x.SkipProgramFolders = value);

    partial void OnAskEachTimeChanged(bool value) => SaveSettings(x => x.AskEachTime = value);

    private void SaveSettings(Action<AppSettings> change)
    {
        if (_settings is null || _store is null) return;

        change(_settings);
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Не удалось сохранить настройки");
        }
    }

    /// <summary>
    /// Импорт перетащенных файлов и папок. Сначала проверка дубликатов; если они найдены, ждём решения пользователя.
    /// Тяжёлая работа идёт в фоновом потоке, окно остаётся живым.
    /// </summary>
    public async Task ImportAsync(IReadOnlyList<string> paths)
    {
        if (_batch is null || IsImporting || HasPendingDuplicates || HasPendingSuspicious || paths.Count == 0) return;

        IsImporting = true;
        CanUndo = false;
        DetailsText = "";
        ProgressValue = 0;
        StatusText = "Проверка дубликатов…";
        _progressLabel = "Проверка дубликатов";

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var progress = new Progress<BatchProgress>(OnProgress); // создан в потоке интерфейса: события вернутся в него же

        BatchPlan plan;
        try
        {
            var options = new ImportOptions(ImportSubfolders, SkipProgramFolders);
            plan = await Task.Run(() => _batch.AnalyzeAsync(paths, progress, token, options));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Сбой проверки дубликатов");
            StatusText = $"Ошибка: {ex.Message}";
            FinishBusy();
            return;
        }

        if (plan.WasCancelled)
        {
            StatusText = "Проверка отменена";
            FinishBusy();
            return;
        }

        LogPlan(plan);

        // Подозрительные папки: сначала спрашиваем про них, потом (если нужно) про дубликаты
        if (plan.SuspiciousFolders.Count > 0)
        {
            var detailed = AskEachTime;
            var built = await Task.Run(() => BuildSuspiciousItems(plan, detailed));
            var more = !detailed && plan.SuspiciousFolders.Count > 5
                ? $"{Environment.NewLine}…и ещё {plan.SuspiciousFolders.Count - 5}"
                : "";

            _pendingPlan = plan;
            SuspiciousItems = detailed ? built.Items : Array.Empty<DecisionItem>();
            HasSuspiciousList = detailed;
            SuspiciousPromptText = detailed
                ? $"Найдено папок с программными файлами: {plan.SuspiciousFolders.Count}. Отмеченные папки будут пропущены. Снимите галочку у тех, которые нужно импортировать."
                : $"Найдено папок с программными файлами: {plan.SuspiciousFolders.Count}. Возможно, это программы или игры, которые лучше не раскладывать по частям."
                  + Environment.NewLine + string.Join(Environment.NewLine, built.Preview) + more;
            StatusText = "Нужно ваше решение";
            HasPendingSuspicious = true;
            FinishBusy();
            return;
        }

        await ProceedWithPlanAsync(plan);
    }

    /// <summary>Дальше по плану: пустой план, дубликаты или сам импорт. Вызывающий уже выставил IsImporting.</summary>
    private async Task ProceedWithPlanAsync(BatchPlan plan)
    {
        if (plan.TotalCount == 0)
        {
            if (plan.SkippedFolders.Count > 0)
            {
                StatusText = $"Нечего импортировать: пропущено папок {plan.SkippedFolders.Count}";
                DetailsText = string.Join(Environment.NewLine,
                                  SkippedFolderText.Lines(plan.SkippedFolders).Concat(plan.Notes).Take(6))
                              + Environment.NewLine
                              + "Чтобы импортировать содержимое такой папки, выключите «Пропускать папки программ и проектов».";
            }
            else
            {
                StatusText = "Нет файлов для импорта";
                DetailsText = string.Join(Environment.NewLine, plan.Notes);
            }

            FinishBusy();
            return;
        }

        if (plan.Duplicates.Count > 0)
        {
            var detailed = AskEachTime && _libraryPaths is not null;
            var items = detailed
                ? await Task.Run(() => BuildDuplicateItems(plan, _libraryPaths!))
                : Array.Empty<DecisionItem>();

            _pendingPlan = plan;
            DuplicateItems = items;
            HasDuplicateList = detailed;
            DuplicatePromptText = detailed
                ? $"Найдено дубликатов: {plan.Duplicates.Count} из {plan.TotalCount}. Отмеченные файлы будут пропущены. Снимите галочку у тех, которые нужно импортировать всё равно."
                : plan.Files.Count == 1
                    ? $"Этот файл уже есть в библиотеке как «{plan.Duplicates.Values.First().Name}». Пропустить его?"
                    : $"Найдено дубликатов: {plan.Duplicates.Count} из {plan.TotalCount}. Эти файлы уже есть в библиотеке.";
            StatusText = "Нужно ваше решение";
            HasPendingDuplicates = true;
            FinishBusy();
            return;
        }

        // Дубликатов относительно библиотеки нет. Политика «пропускать» всё равно включена:
        // она ловит одинаковые файлы внутри самого пакета.
        await RunImportAsync(plan, DuplicateHandling.Skip);
    }

    /// <summary>Всё, что Vortex решил не трогать, и почему, остаётся в журнале приложения.</summary>
    private static void LogPlan(BatchPlan plan)
    {
        foreach (var folder in plan.SkippedFolders)
            Log.Information("Пропущена папка {Folder}: {Reason}", folder.FolderPath, folder.Reason);

        foreach (var folder in plan.SuspiciousFolders)
            Log.Information("Подозрительная папка {Folder}: {Reason}, файлов внутри: {Count}",
                folder.FolderPath, folder.Reason, folder.Files.Count);

        foreach (var note in plan.Notes)
            Log.Information("Импорт, заметка: {Note}", note);
    }

    [RelayCommand]
    private async Task SkipSuspiciousAsync()
        => await ResolveSuspiciousAsync(plan => plan.ResolveSuspicious(SuspiciousHandling.Skip));

    [RelayCommand]
    private async Task ImportSuspiciousAsync()
        => await ResolveSuspiciousAsync(plan => plan.ResolveSuspicious(SuspiciousHandling.ImportAnyway));

    [RelayCommand]
    private async Task ApplySuspiciousSelectionAsync()
    {
        var skip = SuspiciousItems.Where(i => i.Skip).Select(i => i.Key).ToList();
        await ResolveSuspiciousAsync(plan => plan.ResolveSuspicious(skip));
    }

    [RelayCommand]
    private void CancelSuspicious()
    {
        _pendingPlan = null;
        HasPendingSuspicious = false;
        HasSuspiciousList = false;
        SuspiciousItems = Array.Empty<DecisionItem>();
        SuspiciousPromptText = "";
        StatusText = "Импорт отменён";
    }

    private async Task ResolveSuspiciousAsync(Func<BatchPlan, BatchPlan> resolve)
    {
        var plan = _pendingPlan;
        if (plan is null || _batch is null) return;

        _pendingPlan = null;
        HasPendingSuspicious = false;
        HasSuspiciousList = false;
        SuspiciousItems = Array.Empty<DecisionItem>();
        SuspiciousPromptText = "";

        IsImporting = true;
        await ProceedWithPlanAsync(resolve(plan));
    }

    /// <summary>Строки для окна решений: описание каждой подозрительной папки. В коротком режиме только первые пять.</summary>
    private static (IReadOnlyList<DecisionItem> Items, IReadOnlyList<string> Preview) BuildSuspiciousItems(
        BatchPlan plan, bool all)
    {
        var items = new List<DecisionItem>();
        var preview = new List<string>();
        var take = all ? plan.SuspiciousFolders.Count : Math.Min(5, plan.SuspiciousFolders.Count);

        foreach (var folder in plan.SuspiciousFolders.Take(take))
        {
            var summary = DecisionDescriber.Summarize(folder.Files);
            var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.FolderPath));

            items.Add(new DecisionItem(
                folder.FolderPath,
                folder.FolderPath,
                "Причина: " + folder.Reason,
                $"Внутри: {summary.Line}; например: {string.Join(", ", summary.SampleNames)}",
                skip: true));

            preview.Add($"«{leaf}»: {folder.Reason}. Внутри: {summary.Line}");
        }

        return (items, preview);
    }

    /// <summary>Строки для сравнения дубликатов: где лежит новый файл и где уже лежащий в библиотеке.</summary>
    private static IReadOnlyList<DecisionItem> BuildDuplicateItems(BatchPlan plan, LibraryPaths library)
    {
        var items = new List<DecisionItem>();

        foreach (var (path, existing) in plan.Duplicates.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var (newLine, existingLine) = DecisionDescriber.DescribeDuplicate(path, existing, library);
            items.Add(new DecisionItem(path, Path.GetFileName(path), newLine, existingLine, skip: true));
        }

        return items;
    }

    [RelayCommand]
    private async Task SkipDuplicatesAsync() => await ResolvePendingAsync(null, DuplicateHandling.Skip);

    [RelayCommand]
    private async Task ImportDuplicatesAsync() => await ResolvePendingAsync(null, DuplicateHandling.ImportAnyway);

    [RelayCommand]
    private async Task ApplyDuplicateSelectionAsync()
    {
        var skip = DuplicateItems.Where(i => i.Skip).Select(i => i.Key).ToList();
        await ResolvePendingAsync(plan => plan.ResolveDuplicates(skip), DuplicateHandling.Skip);
    }

    [RelayCommand]
    private void CancelDuplicates()
    {
        _pendingPlan = null;
        HasPendingDuplicates = false;
        HasDuplicateList = false;
        DuplicateItems = Array.Empty<DecisionItem>();
        DuplicatePromptText = "";
        StatusText = "Импорт отменён";
    }

    private async Task ResolvePendingAsync(Func<BatchPlan, BatchPlan>? adjust, DuplicateHandling handling)
    {
        var plan = _pendingPlan;
        if (plan is null || _batch is null) return;

        _pendingPlan = null;
        HasPendingDuplicates = false;
        HasDuplicateList = false;
        DuplicateItems = Array.Empty<DecisionItem>();
        DuplicatePromptText = "";

        IsImporting = true;
        await RunImportAsync(adjust is null ? plan : adjust(plan), handling);
    }

    /// <summary>Сам импорт по готовому плану. Вызывающий уже выставил IsImporting.</summary>
    private async Task RunImportAsync(BatchPlan plan, DuplicateHandling handling)
    {
        if (_batch is null) return;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var deleteOriginals = DeleteOriginals;
        var progress = new Progress<BatchProgress>(OnProgress);

        IsImporting = true;
        ProgressValue = 0;
        StatusText = "Подготовка…";
        _progressLabel = "Файл";

        try
        {
            var result = await Task.Run(() => _batch.ImportAsync(plan, handling, deleteOriginals, progress, token));

            _lastBatchId = result.BatchId;
            StatusText = result.Summary();
            DetailsText = string.Join(Environment.NewLine, result.DetailLines(6));
            CanUndo = result.ImportedCount > 0;

            Log.Information("Пакетный импорт {Batch}: {Summary}", result.BatchId, result.Summary());
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Сбой пакетного импорта");
            StatusText = $"Ошибка импорта: {ex.Message}";
        }
        finally
        {
            FinishBusy();
        }
    }

    private void FinishBusy()
    {
        IsImporting = false;
        ProgressValue = 0;
        _cts?.Dispose();
        _cts = null;
    }

    private void OnProgress(BatchProgress p)
    {
        if (!IsImporting) return; // запоздавшее событие после завершения не должно затирать итог

        ProgressValue = p.OverallFraction * 100;
        StatusText = p.CurrentFile.Length == 0
            ? "Подготовка…"
            : $"{_progressLabel} {Math.Min(p.Done + 1, p.Total)} из {p.Total}: {p.CurrentFile}";
    }

    partial void OnSelectedTagChanged(TagListItem? value)
    {
        if (value is null) return;

        _selectedTagId = value.Id;
        if (_suppressTagChange) return;
        _ = LoadFilesAsync(value.Id);
    }

    /// <summary>Поле поиска: в списке тегов остаются только теги, найденные в деревьях BST.</summary>
    partial void OnSearchTextChanged(string value)
    {
        if (_tagIndex is null) return;

        _suppressTagChange = true;
        try
        {
            Tags = BuildVisibleTags();
            SelectedTag = Tags.FirstOrDefault(i => i.Id == _selectedTagId);
        }
        finally
        {
            _suppressTagChange = false;
        }

        ScheduleSearchLog(value);
    }

    /// <summary>
    /// Поиск выполняется на каждую букву, а в журнал попадает только запрос, на котором пользователь остановился:
    /// иначе «изо» дало бы три записи («и», «из», «изо»). Обновление списков после импорта сюда не попадает.
    /// </summary>
    private void ScheduleSearchLog(string query)
    {
        _logDelay?.Cancel();
        _logDelay?.Dispose();
        _logDelay = null;

        var result = _lastSearch;
        var index = _tagIndex;
        var log = _searchLog;
        if (log is null || index is null || result is null || string.IsNullOrWhiteSpace(query)) return;

        var cts = _logDelay = new CancellationTokenSource();
        var token = cts.Token;
        var text = query.Trim();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SearchLogDelayMs, token);
                log.Record(SearchLogEntry.From(text, result, index));
            }
            catch (OperationCanceledException)
            {
                // пользователь продолжил печатать: этот запрос промежуточный
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Не удалось записать поиск в журнал");
            }
        });
    }

    private IReadOnlyList<TagListItem> BuildVisibleTags()
    {
        var all = _allTagItems;
        if (_tagIndex is null || all.Count == 0 || string.IsNullOrWhiteSpace(SearchText))
        {
            SearchInfoText = "";
            _lastSearch = null;
            return all;
        }

        var result = _tagIndex.Search(SearchText);
        _lastSearch = result;
        SearchInfoText = $"Найдено тегов: {result.Hits.Count}  ({result.Method.ToUpperInvariant()}, {result.ElapsedMs:0.###} мс)";

        var visible = new List<TagListItem> { all[0] };   // «Все файлы» остаётся всегда
        visible.AddRange(result.Hits.Select(h => new TagListItem(h.TagId, $"{h.Name} ({h.FileCount})")));
        return visible;
    }

    /// <summary>Перечитывает теги и список файлов. Выбранный тег сохраняется, если он ещё существует.</summary>
    public async Task RefreshAsync()
    {
        if (_repo is null) return;

        var version = ++_loadVersion;
        var currentId = _selectedTagId;

        try
        {
            var data = await Task.Run(() =>
            {
                var index = _indexLoader?.Load();
                var total = _repo.CountFiles();
                var items = new List<TagListItem> { new(null, $"Все файлы ({total})") };
                items.AddRange(_repo.GetTagCounts().Select(t => new TagListItem(t.TagId, $"{t.Name} ({t.FileCount})")));

                var selectedId = items.Any(i => i.Id == currentId) ? currentId : null;
                var rows = _repo.GetFiles(selectedId).Select(ToListItem).ToList();
                return (Items: items, SelectedId: selectedId, Rows: rows, Total: total, Index: index);
            });

            if (version != _loadVersion) return;

            _suppressTagChange = true;
            try
            {
                _tagIndex = data.Index;
                _allTagItems = data.Items;
                _selectedTagId = data.SelectedId;
                Tags = BuildVisibleTags();
                SelectedTag = Tags.FirstOrDefault(i => i.Id == data.SelectedId);
            }
            finally
            {
                _suppressTagChange = false;
            }

            Files = data.Rows;
            FilesCountText = $"Показано: {data.Rows.Count} из {data.Total}";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Не удалось обновить список файлов");
        }
    }

    private async Task LoadFilesAsync(long? tagId)
    {
        if (_repo is null) return;

        var version = ++_loadVersion;
        try
        {
            var data = await Task.Run(() =>
                (Rows: _repo.GetFiles(tagId).Select(ToListItem).ToList(), Total: _repo.CountFiles()));

            if (version != _loadVersion) return;

            Files = data.Rows;
            FilesCountText = $"Показано: {data.Rows.Count} из {data.Total}";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Не удалось загрузить список файлов");
        }
    }

    private static FileListItem ToListItem(FileRow r)
        => new(r.Id, r.Name,
            $"{r.RelPath}  ·  {SizeFormat.Format(r.SizeBytes)}  ·  {r.AddedAtUtc.ToLocalTime():dd.MM.yyyy HH:mm}");

    /// <summary>
    /// Сверка базы и папки Library: файл без записи, запись без файла, другой размер (и по желанию содержимое).
    /// Только отчёт: ничего не исправляется и не удаляется.
    /// </summary>
    [RelayCommand]
    private async Task CheckIntegrityAsync()
    {
        if (_integrity is null || IsImporting || HasPendingDuplicates || HasPendingSuspicious) return;

        var undoWasAvailable = CanUndo;
        IsImporting = true;
        CanUndo = false;
        DetailsText = "";
        ProgressValue = 0;
        StatusText = "Проверка библиотеки…";

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var verify = VerifyContent;
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            if (!IsImporting) return;
            ProgressValue = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
            StatusText = $"Проверка содержимого: {p.Done} из {p.Total}";
        });

        try
        {
            var report = await Task.Run(() => _integrity.CheckAsync(verify, progress, token));

            StatusText = report.Summary();
            DetailsText = string.Join(Environment.NewLine, report.Lines(8));

            foreach (var issue in report.Issues.Take(200))
                Log.Warning("Целостность библиотеки: {Message}", issue.Message);
            Log.Information("Проверка целостности: {Summary}", report.Summary());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Сбой проверки целостности");
            StatusText = $"Ошибка проверки: {ex.Message}";
        }
        finally
        {
            FinishBusy();
            CanUndo = undoWasAvailable && _lastBatchId is not null;
        }
    }

    // ---------- ИИ-сервер (временная панель для проверки L2.2) ----------

    /// <summary>Запоминает папку с llama-server и моделями и сразу показывает, что в ней найдено.</summary>
    public void SetAiFolder(string path)
    {
        AiFolder = path;
        SaveSettings(x => x.AiFolder = path);

        try
        {
            var options = LlamaServerOptions.FromFolder(path);
            AiStatusText = $"Найдено: {Path.GetFileName(options.ExecutablePath)}, модель {Path.GetFileName(options.ModelPath)}, "
                           + (options.MmprojPath is null ? "без mmproj (только текст)" : Path.GetFileName(options.MmprojPath));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            AiStatusText = ex.Message;
        }
    }

    [RelayCommand]
    private async Task StartAiAsync()
    {
        if (IsAiBusy || IsAiRunning) return;

        if (string.IsNullOrWhiteSpace(AiFolder))
        {
            AiStatusText = "Сначала выберите папку с llama-server и моделями";
            return;
        }

        IsAiBusy = true;
        AiStatusText = "Запуск ИИ-сервера, модель загружается…";
        _aiStartCts = new CancellationTokenSource();
        var token = _aiStartCts.Token;
        var clock = Stopwatch.StartNew();
        LlamaServerHost? host = null;

        try
        {
            var options = LlamaServerOptions.FromFolder(AiFolder);
            host = new LlamaServerHost(options);
            host.LogLine += line => Log.Debug("llama-server: {Line}", line);

            await host.StartAsync(token);

            _ai = host;
            IsAiRunning = true;
            AiStatusText = $"ИИ-сервер работает: {host.BaseUri} (запуск {clock.Elapsed.TotalSeconds:0.0} с, модель {Path.GetFileName(options.ModelPath)})";
            Log.Information("ИИ-сервер запущен: {Uri}, процесс {Pid}, запуск {Seconds:0.0} с",
                host.BaseUri, host.LastProcessId, clock.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            AiStatusText = "Запуск ИИ-сервера отменён";
            if (host is not null) await host.DisposeAsync();
        }
        catch (Exception ex) when (ex is EmbedderException or FileNotFoundException or DirectoryNotFoundException)
        {
            Log.Warning(ex, "Не удалось запустить ИИ-сервер");
            AiStatusText = ex.Message;
            if (host is not null) await host.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Сбой запуска ИИ-сервера");
            AiStatusText = $"Ошибка: {ex.Message}";
            if (host is not null) await host.DisposeAsync();
        }
        finally
        {
            IsAiBusy = false;
            _aiStartCts?.Dispose();
            _aiStartCts = null;
        }
    }

    [RelayCommand]
    private async Task StopAiAsync()
    {
        var host = _ai;
        if (host is null || IsAiBusy) return;

        IsAiBusy = true;
        try
        {
            await host.DisposeAsync();
        }
        finally
        {
            _ai = null;
            IsAiRunning = false;
            IsAiBusy = false;
            AiStatusText = "ИИ-сервер остановлен";
            Log.Information("ИИ-сервер остановлен");
        }
    }

    /// <summary>
    /// При закрытии окна: останавливает сервер. Ожидание вынесено в фоновый поток, иначе ожидание в потоке интерфейса
    /// могло бы заблокироваться само на себе. Если сервер всё же не успел остановиться, его добьёт Job Object.
    /// </summary>
    public void Shutdown()
    {
        _aiStartCts?.Cancel();

        var host = _ai;
        _ai = null;
        if (host is not null)
            Task.Run(() => host.DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoLastAsync()
    {
        if (_service is null || _lastBatchId is null) return;

        var batchId = _lastBatchId;
        IsImporting = true;
        CanUndo = false;
        ProgressValue = 0;
        StatusText = "Отмена импорта…";
        DetailsText = "";

        try
        {
            var results = await Task.Run(() => _service.UndoBatchAsync(batchId));

            var restored = results.Count(r => r.RestoredOriginalPath is not null);
            var toTrash = results.Count(r => r.Outcome == UndoOutcome.MovedToTrash);

            StatusText = $"Импорт отменён, файлов: {results.Count}"
                         + (restored > 0 ? $", оригиналов возвращено: {restored}" : "");
            if (toTrash > 0)
                DetailsText = $"Файлов перенесено в корзину Vortex (изменены после импорта): {toTrash}";

            _lastBatchId = null;
            Log.Information("Импорт {Batch} отменён", batchId);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            // Не потеряли ничего: уже отменённое отменено, остальное на месте. Повторное нажатие продолжит.
            Log.Error(ex, "Отмена импорта {Batch} остановлена", batchId);
            StatusText = $"Отмена остановлена: {ex.Message}";
            CanUndo = true;
        }
        finally
        {
            IsImporting = false;
        }
    }
}