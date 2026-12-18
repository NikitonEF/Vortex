using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Vortex.App.ViewModels;

namespace Vortex.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public MainWindow(MainViewModel viewModel) : this()
    {
        DataContext = viewModel;
        Opened += async (_, _) => await viewModel.RefreshAsync();
        Closed += (_, _) => viewModel.Shutdown();   // останавливает ИИ-сервер при закрытии окна
    }

    private async void OnPickAiFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Папка с llama-server.exe и моделями",
            AllowMultiple = false
        });

        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null) vm.SetAiFolder(path);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = DataContext is MainViewModel { IsImporting: false, HasPendingDuplicates: false, HasPendingSuspicious: false }
                      && e.DataTransfer.TryGetFiles() is not null;

        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not MainViewModel vm) return;

        // Пути нужно достать сразу, пока событие не закончилось: после await данные перетаскивания недоступны
        var items = e.DataTransfer.TryGetFiles();
        if (items is null) return;

        var paths = items
            .Select(item => item.TryGetLocalPath())
            .OfType<string>()
            .ToList();

        if (paths.Count > 0)
            await vm.ImportAsync(paths);
    }
}