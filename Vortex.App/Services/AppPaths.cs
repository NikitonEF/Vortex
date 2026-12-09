using System;
using System.IO;

namespace Vortex.App.Services;

public static class AppPaths
{
    public static string SettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Vortex", "settings.json");
}