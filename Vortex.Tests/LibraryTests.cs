using Vortex.Core.Library;

namespace Vortex.Tests;

public class LibraryTests
{
    private const long GB = 1024L * 1024 * 1024;

    [Fact]
    public void EnsureCreated_CreatesAllFolders()
    {
        using var tmp = new TempDir();
        var paths = new LibraryPaths(Path.Combine(tmp.Path, "Vortex"));

        Assert.False(paths.Exists);
        paths.EnsureCreated();

        Assert.True(paths.Exists);
        Assert.True(Directory.Exists(paths.ModelsDir));
        Assert.True(Directory.Exists(paths.TrashDir));
        Assert.True(Directory.Exists(paths.BackupsDir));
    }

    [Theory]
    [InlineData(@"C:\Users\Me\OneDrive\Vortex", true)]
    [InlineData(@"C:\Users\Me\Dropbox\Vortex", true)]
    [InlineData(@"D:\Vortex", false)]
    public void IsInsideSyncedFolder_DetectsCloudFolders(string path, bool expected) =>
        Assert.Equal(expected, LibraryValidator.IsInsideSyncedFolder(path));

    [Fact]
    public void Validate_EmptyPath_IsError() =>
        Assert.False(LibraryValidator.Validate("  ").IsOk);

    [Fact]
    public void Validate_RelativePath_IsError() =>
        Assert.False(LibraryValidator.Validate(@"Vortex\Data").IsOk);

    [Fact]
    public void Validate_LowFreeSpace_IsError()
    {
        using var tmp = new TempDir();
        Assert.False(LibraryValidator.Validate(tmp.Path, _ => 1 * GB).IsOk);
    }

    [Fact]
    public void Validate_MediumFreeSpace_IsWarningOnly()
    {
        using var tmp = new TempDir();
        var r = LibraryValidator.Validate(tmp.Path, _ => 5 * GB);

        Assert.True(r.IsOk);
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void Validate_PlentyOfSpace_NoMessages()
    {
        using var tmp = new TempDir();
        var r = LibraryValidator.Validate(tmp.Path, _ => 100 * GB);

        Assert.True(r.IsOk);
        Assert.Empty(r.Warnings);
    }
}