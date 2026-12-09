using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Vortex.Core.Library;

public enum LastAccessState
{
    Unknown,
    Enabled,
    Disabled
}

/// <summary>
/// Включено ли в Windows обновление времени последнего доступа к файлам
/// (то же, что `fsutil behavior query disablelastaccess`, но через реестр:
/// не нужен запуск процесса, не зависит от языка системы).
/// Бит 0 значения NtfsDisableLastAccessUpdate: 1 = обновление выключено.
/// </summary>
public static class LastAccessCheck
{
    /// <summary>Чистая функция, чтобы тестировать без реестра.</summary>
    public static LastAccessState Interpret(int? rawValue)
    {
        if (rawValue is null) return LastAccessState.Unknown;
        return (rawValue.Value & 1) != 0 ? LastAccessState.Disabled : LastAccessState.Enabled;
    }

    public static LastAccessState Query()
        => OperatingSystem.IsWindows() ? QueryWindows() : LastAccessState.Unknown;

    [SupportedOSPlatform("windows")]
    private static LastAccessState QueryWindows()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
            var value = key?.GetValue("NtfsDisableLastAccessUpdate");
            return Interpret(value is int i ? i : null);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                       or UnauthorizedAccessException
                                       or IOException)
        {
            return LastAccessState.Unknown;
        }
    }

    public const string DisabledWarning =
        "В Windows выключено обновление времени доступа к файлам. " +
        "Vortex будет считать «давность» файла только по открытиям внутри Vortex.";
}