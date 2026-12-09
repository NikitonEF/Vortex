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