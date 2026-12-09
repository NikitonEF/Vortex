using Avalonia.Controls;

namespace Vortex.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(string libraryRoot) : this()
    {
        RootText.Text = $"Библиотека: {libraryRoot}";
    }
}