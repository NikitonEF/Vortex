using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Serilog;
using Vortex.App.Services;
using Vortex.App.ViewModels;
using Vortex.App.Views;
using Vortex.Core.Files;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Vortex.Core.Search;
using Vortex.Core.Settings;
using Vortex.Data;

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
                    var db = InitDatabase(paths);
                    desktop.MainWindow = CreateMainWindow(paths, db, store, settings);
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
                var db = InitDatabase(paths);
                settings.LibraryRoot = paths.Root;
                store.Save(settings);
                Log.Information("Библиотека создана: {Root}", paths.Root);

                var main = CreateMainWindow(paths, db, store, settings);
                desktop.MainWindow = main;
                main.Show();
                setup.Close();
            };
            desktop.MainWindow = setup;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static VortexDatabase InitDatabase(LibraryPaths paths)
    {
        var db = new VortexDatabase(paths.DatabasePath);
        var version = db.Initialize();
        Log.Information("База данных: {Path}, версия схемы {Version}", db.FilePath, version);

        var interrupted = new ImportService(db, paths).RecoverInterrupted();
        if (interrupted > 0)
            Log.Warning("Прерванных операций после прошлого запуска: {Count}", interrupted);

        return db;
    }

    private static MainWindow CreateMainWindow(
        LibraryPaths paths, VortexDatabase db, JsonSettingsStore store, AppSettings settings)
    {
        var service = new ImportService(db, paths);
        var batch = new BatchImporter(service, paths, new DuplicateFinder(db, paths));
        var repo = new FileRepository(db);
        var indexLoader = new TagIndexLoader(db);
        var searchLog = new SearchLog(db);
        var viewModel = new MainViewModel(paths.Root, service, batch, repo, indexLoader, searchLog, store, settings);
        return new MainWindow(viewModel);
    }
}