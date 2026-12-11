using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Serilog;
using Vortex.App.Services;
using Vortex.App.Views;
using Vortex.Core.Library;
using Vortex.Core.Settings;
using Vortex.Data;
using Vortex.Core.Import;

namespace Vortex.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var store = new JsonSettingsStore(AppPaths.SettingsFile);
            var settings = store.Load();

            string? reason = null;

            if (!string.IsNullOrWhiteSpace(settings.LibraryRoot))
            {
                var paths = new LibraryPaths(settings.LibraryRoot);
                if (paths.Exists)
                {
                    Log.Information("Библиотека: {Root}", paths.Root);
                    InitDatabase(paths);
                    desktop.MainWindow = new MainWindow(paths.Root);
                    base.OnFrameworkInitializationCompleted();
                    return;
                }

                Log.Warning("Библиотека не найдена: {Root}", settings.LibraryRoot);
                reason = $"Библиотека не найдена: {settings.LibraryRoot}. " +
                         "Подключите диск или выберите другую папку.";
            }

            var setup = new SetupWindow(reason);
            setup.LibraryChosen += root =>
            {
                var paths = new LibraryPaths(root);
                paths.EnsureCreated();
                InitDatabase(paths);
                settings.LibraryRoot = paths.Root;
                store.Save(settings);
                Log.Information("Библиотека создана: {Root}", paths.Root);

                var main = new MainWindow(paths.Root);
                desktop.MainWindow = main;
                main.Show();
                setup.Close();
            };
            desktop.MainWindow = setup;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void InitDatabase(LibraryPaths paths)
    {
        var db = new VortexDatabase(paths.DatabasePath);
        var version = db.Initialize();
        Log.Information("База данных: {Path}, версия схемы {Version}", db.FilePath, version);

        var interrupted = new ImportService(db, paths).RecoverInterrupted();
        if (interrupted > 0)
            Log.Warning("Прерванных операций после прошлого запуска: {Count}", interrupted);
    }
}