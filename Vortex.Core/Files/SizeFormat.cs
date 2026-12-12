using System.Globalization;

namespace Vortex.Core.Files;

public static class SizeFormat
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly string[] Units = { "КБ", "МБ", "ГБ", "ТБ" };

    /// <summary>Размер для людей: «1023 Б», «1,5 КБ», «150 МБ». Всегда с русской десятичной запятой.</summary>
    public static string Format(long bytes)
    {
        if (bytes < 1024) return $"{Math.Max(0, bytes)} Б";

        double value = bytes;
        var unit = -1;
        do
        {
            value /= 1024;
            unit++;
        } while (value >= 1024 && unit < Units.Length - 1);

        return value.ToString(value >= 100 ? "0" : "0.#", Ru) + " " + Units[unit];
    }
}