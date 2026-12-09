namespace Vortex.Core.Library;

public sealed class LibraryPaths
{
    public LibraryPaths(string root) => Root = Path.GetFullPath(root);

    public string Root { get; }
    public string LibraryDir => Path.Combine(Root, "Library");
    public string ServiceDir => Path.Combine(Root, ".vortex");
    public string DatabasePath => Path.Combine(ServiceDir, "vortex.db");
    public string ModelsDir => Path.Combine(ServiceDir, "models");
    public string TrashDir => Path.Combine(ServiceDir, "trash");
    public string BackupsDir => Path.Combine(ServiceDir, "backups");

    public bool Exists => Directory.Exists(LibraryDir) && Directory.Exists(ServiceDir);

    /// <summary>
    /// Из папки, выбранной пользователем, получает корень библиотеки:
    /// сама папка, если она уже называется Vortex или уже является библиотекой,
    /// иначе подпапка Vortex внутри неё.
    /// </summary>
    public static string ResolveRoot(string chosenFolder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosenFolder));
        if (string.Equals(Path.GetFileName(full), "Vortex", StringComparison.OrdinalIgnoreCase)
            || new LibraryPaths(full).Exists)
            return full;
        return Path.Combine(full, "Vortex");
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(LibraryDir);
        Directory.CreateDirectory(ServiceDir);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(TrashDir);
        Directory.CreateDirectory(BackupsDir);

        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(ServiceDir);
            info.Attributes |= FileAttributes.Hidden;
        }
    }
}