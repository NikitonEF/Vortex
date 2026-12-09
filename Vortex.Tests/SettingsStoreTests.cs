using Vortex.Core.Settings;

namespace Vortex.Tests;

public class SettingsStoreTests
{
    [Fact]
    public void SaveThenLoad_ReturnsSameRoot()
    {
        using var tmp = new TempDir();
        var file = Path.Combine(tmp.Path, "sub", "settings.json");

        new JsonSettingsStore(file).Save(new AppSettings { LibraryRoot = @"D:\Vortex" });

        Assert.Equal(@"D:\Vortex", new JsonSettingsStore(file).Load().LibraryRoot);
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        using var tmp = new TempDir();
        var store = new JsonSettingsStore(Path.Combine(tmp.Path, "none.json"));

        Assert.Null(store.Load().LibraryRoot);
    }

    [Fact]
    public void Load_CorruptFile_ReturnsDefaults()
    {
        using var tmp = new TempDir();
        var file = Path.Combine(tmp.Path, "settings.json");
        File.WriteAllText(file, "{ это не json");

        Assert.Null(new JsonSettingsStore(file).Load().LibraryRoot);
    }
}