namespace Vortex.Core;

public static class AppInfo
{
    public const string Name = "Vortex";

    public static string Version =>
        typeof(AppInfo).Assembly.GetName().Version?.ToString() ?? "0.0.0";
}