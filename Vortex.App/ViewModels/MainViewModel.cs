using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using Vortex.Core.Files;
using Vortex.Core.Import;
using Vortex.Core.Search;
using Vortex.Core.Settings;

namespace Vortex.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly ImportService? _service;
    private readonly BatchImporter? _batch;
    private readonly FileRepository? _repo;
    private readonly TagIndexLoader? _indexLoader;
    private readonly JsonSettingsStore? _store;
    private readonly AppSettings? _settings;

    private CancellationTokenSource? _cts;
    private string? _lastBatchId;
    private BatchPlan? _pendingPlan;   // найдены дубликаты, ждём решения пользователя
    private string _progressLabel = "Файл";
    private int _loadVersion;          // чтобы запоздавший ответ на старый клик не перезаписал свежий
    private bool _suppressTagChange;   // при программной смене выбора не перезагружать список
    private long? _selectedTagId;      // какой тег выбран на самом деле (сам список при поиске может его не содержать)
    private TagIndex? _tagIndex;       // деревья тегов в памяти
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
        TagIndexLoader indexLoader, JsonSettingsStore store, AppSettings settings)
    {
        _service = service;
        _batch = batch;
        _repo = repo;
        _indexLoader = indexLoader;
        _store = store;
        _settings = settings;

        LibraryText = $"Библиотека: {libraryRoot}";
        // Без уведомлений: незачем сразу перезаписывать настройки
        _deleteOriginals = settings.DeleteOriginalAfterImport;
        _importSubfolders = settings.ImportSubfolders;
        _skipProgramFolders = settings.SkipProgramFolders;
    }

    partial void OnDeleteOriginalsChanged(bool value) => SaveSettings(x => x.DeleteOriginalAfterImport = value);

    partial void OnImportSubfoldersChanged(bool value) => SaveSettings(x => x.ImportSubfolders = value);

    partial void OnSkipProgramFoldersChanged(bool value) => SaveSettings(x => x.SkipProgramFolders = value);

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
        if (_batch is null || IsImporting || HasPendingDuplicates || paths.Count == 0) return;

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

        if (plan.TotalCount == 0)
        {
            if (plan.SkippedFolders.Count > 0)
            {
                StatusText = $"Нечего импортировать: пропущено папок {plan.SkippedFolders.Count}";
                DetailsText = string.Join(Environment.NewLine, SkippedFolderText.Lines(plan.SkippedFolders).Take(5))
                              + Environment.NewLine
                              + "Чтобы импортировать содержимое такой папки, выключите «Пропускать папки программ и проектов».";
            }
            else
            {
                StatusText = "Нет файлов для импорта";
            }

            FinishBusy();
            return;
        }

        if (plan.Duplicates.Count > 0)
        {
            _pendingPlan = plan;
            DuplicatePromptText = plan.Files.Count == 1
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

    [RelayCommand]
    private async Task SkipDuplicatesAsync() => await ResolvePendingAsync(DuplicateHandling.Skip);

    [RelayCommand]
    private async Task ImportDuplicatesAsync() => await ResolvePendingAsync(DuplicateHandling.ImportAnyway);

    [RelayCommand]
    private void CancelDuplicates()
    {
        _pendingPlan = null;
        HasPendingDuplicates = false;
        DuplicatePromptText = "";
        StatusText = "Импорт отменён";
    }

    private async Task ResolvePendingAsync(DuplicateHandling handling)
    {
        var plan = _pendingPlan;
        if (plan is null || _batch is null) return;

        _pendingPlan = null;
        HasPendingDuplicates = false;
        DuplicatePromptText = "";

        IsImporting = true;
        await RunImportAsync(plan, handling);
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
            DetailsText = string.Join(Environment.NewLine, result.DetailLines(5));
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
    }

    private IReadOnlyList<TagListItem> BuildVisibleTags()
    {
        var all = _allTagItems;
        if (_tagIndex is null || all.Count == 0 || string.IsNullOrWhiteSpace(SearchText))
        {
            SearchInfoText = "";
            return all;
        }

        var result = _tagIndex.Search(SearchText);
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