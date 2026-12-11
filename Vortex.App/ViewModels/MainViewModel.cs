using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using Vortex.Core.Import;
using Vortex.Core.Settings;

namespace Vortex.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly ImportService? _service;
    private readonly BatchImporter? _batch;
    private readonly JsonSettingsStore? _store;
    private readonly AppSettings? _settings;

    private CancellationTokenSource? _cts;
    private string? _lastBatchId;

    [ObservableProperty] private string _libraryText = "";
    [ObservableProperty] private string _statusText = "Перетащите файлы или папки в это окно";
    [ObservableProperty] private string _detailsText = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private bool _deleteOriginals;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    private bool _canUndo;

    /// <summary>Для дизайнера и предпросмотра XAML.</summary>
    public MainViewModel()
    {
        LibraryText = "Библиотека: (предпросмотр)";
    }

    public MainViewModel(
        string libraryRoot, ImportService service, BatchImporter batch,
        JsonSettingsStore store, AppSettings settings)
    {
        _service = service;
        _batch = batch;
        _store = store;
        _settings = settings;

        LibraryText = $"Библиотека: {libraryRoot}";
        _deleteOriginals = settings.DeleteOriginalAfterImport; // без уведомлений: незачем сразу перезаписывать настройки
    }

    partial void OnDeleteOriginalsChanged(bool value)
    {
        if (_settings is null || _store is null) return;

        _settings.DeleteOriginalAfterImport = value;
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Не удалось сохранить настройки");
        }
    }

    /// <summary>Импорт перетащенных файлов и папок. Тяжёлая работа идёт в фоновом потоке, окно остаётся живым.</summary>
    public async Task ImportAsync(IReadOnlyList<string> paths)
    {
        if (_batch is null || IsImporting || paths.Count == 0) return;

        IsImporting = true;
        CanUndo = false;
        DetailsText = "";
        ProgressValue = 0;
        StatusText = "Подготовка…";

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var deleteOriginals = DeleteOriginals;
        var progress = new Progress<BatchProgress>(OnProgress); // создан в потоке интерфейса: события вернутся в него же

        try
        {
            var result = await Task.Run(() => _batch.ImportAsync(paths, deleteOriginals, progress, token));

            _lastBatchId = result.BatchId;
            StatusText = result.Summary();
            DetailsText = string.Join(Environment.NewLine, result.DetailLines(5));
            CanUndo = result.ImportedCount > 0;

            Log.Information("Пакетный импорт {Batch}: {Summary}", result.BatchId, result.Summary());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Сбой пакетного импорта");
            StatusText = $"Ошибка импорта: {ex.Message}";
        }
        finally
        {
            IsImporting = false;
            ProgressValue = 0;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void OnProgress(BatchProgress p)
    {
        if (!IsImporting) return; // запоздавшее событие после завершения не должно затирать итог

        ProgressValue = p.OverallFraction * 100;
        StatusText = p.CurrentFile.Length == 0
            ? "Подготовка…"
            : $"Файл {Math.Min(p.Done + 1, p.Total)} из {p.Total}: {p.CurrentFile}";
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