using Vortex.Core.Library;
using Xunit;

namespace Vortex.Tests;

public class LibraryRootTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-test-" + Guid.NewGuid().ToString("N"));

    public LibraryRootTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    [Fact]
    public void ResolveRoot_AddsVortexFolder()
    {
        var root = LibraryPaths.ResolveRoot(_tmp);
        Assert.Equal(Path.Combine(_tmp, "Vortex"), root);
    }

    [Fact]
    public void ResolveRoot_KeepsFolderAlreadyNamedVortex()
    {
        var chosen = Path.Combine(_tmp, "vortex"); // регистр не важен
        Assert.Equal(chosen, LibraryPaths.ResolveRoot(chosen));
    }

    [Fact]
    public void ResolveRoot_ReusesFolderThatIsAlreadyALibrary()
    {
        var chosen = Path.Combine(_tmp, "MyStuff");
        new LibraryPaths(chosen).EnsureCreated();
        Assert.Equal(chosen, LibraryPaths.ResolveRoot(chosen));
    }

    [Fact]
    public void ResolveRoot_IgnoresTrailingSeparator()
    {
        var chosen = Path.Combine(_tmp, "Vortex") + Path.DirectorySeparatorChar;
        Assert.Equal(Path.Combine(_tmp, "Vortex"), LibraryPaths.ResolveRoot(chosen));
    }

    [Fact]
    public void EnsureCreated_ThenExists_AndSecondCallDoesNotBreak()
    {
        var paths = new LibraryPaths(LibraryPaths.ResolveRoot(_tmp));
        paths.EnsureCreated();
        paths.EnsureCreated();
        Assert.True(paths.Exists);
        Assert.True(Directory.Exists(Path.Combine(_tmp, "Vortex", "Library")));
        Assert.True(Directory.Exists(Path.Combine(_tmp, "Vortex", ".vortex", "models")));
    }

    [Fact]
    public void Validate_WarnsWhenTargetVortexFolderHasForeignFiles()
    {
        var target = Path.Combine(_tmp, "Vortex");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "чужой.txt"), "x");

        var result = LibraryValidator.Validate(_tmp, _ => 100L * 1024 * 1024 * 1024);

        Assert.True(result.IsOk);
        Assert.Contains(result.Warnings, w => w.Contains("уже существует"));
    }

    [Fact]
    public void Validate_NoWarningForExistingLibrary()
    {
        new LibraryPaths(Path.Combine(_tmp, "Vortex")).EnsureCreated();

        var result = LibraryValidator.Validate(_tmp, _ => 100L * 1024 * 1024 * 1024);

        Assert.DoesNotContain(result.Warnings, w => w.Contains("уже существует"));
    }

    [Theory]
    [InlineData(null, LastAccessState.Unknown)]
    [InlineData(0, LastAccessState.Enabled)]
    [InlineData(1, LastAccessState.Disabled)]
    [InlineData(unchecked((int)0x80000002), LastAccessState.Enabled)]   // системное, включено
    [InlineData(unchecked((int)0x80000003), LastAccessState.Disabled)]  // системное, выключено
    public void LastAccess_Interpret(int? raw, LastAccessState expected)
        => Assert.Equal(expected, LastAccessCheck.Interpret(raw));
}