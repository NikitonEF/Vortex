using Vortex.Core;

namespace Vortex.Tests;

public class AppInfoTests
{
    [Fact]
    public void Name_IsVortex() => Assert.Equal("Vortex", AppInfo.Name);
}