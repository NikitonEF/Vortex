using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Vortex.Core.Library;

namespace Vortex.App.Views;

public partial class SetupWindow : Window
{
    public event Action<string>? LibraryChosen;

    public SetupWindow() : this(null)
    {
    }

    public SetupWindow(string? reason)
    {
        InitializeComponent();
        if (!string.IsNullOrEmpty(reason))
        {
            ReasonText.Text = reason;
            ReasonText.IsVisible = true;
        }
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите папку для библиотеки Vortex",
            AllowMultiple = false
        });

        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (path != null) PathBox.Text = path;
    }

    private void OnCreate(object? sender, RoutedEventArgs e)
    {
        var path = PathBox.Text?.Trim() ?? "";
        var result = LibraryValidator.Validate(path);

        if (LastAccessCheck.Query() == LastAccessState.Disabled)
            result.Warnings.Add(LastAccessCheck.DisabledWarning);

        ErrorText.Text = string.Join("\n", result.Errors);
        ErrorText.IsVisible = result.Errors.Count > 0;
        WarningText.Text = string.Join("\n", result.Warnings);
        WarningText.IsVisible = result.Warnings.Count > 0;

        if (result.Errors.Count > 0) return;

        if (result.Warnings.Count > 0 && IgnoreWarnings.IsChecked != true)
        {
            IgnoreWarnings.IsVisible = true; // нужно подтверждение
            return;
        }

        LibraryChosen?.Invoke(LibraryPaths.ResolveRoot(path));
    }
}