using System.Text;

namespace Vortex.Core.Tags;

public static class TagNames
{
    /// <summary>Имя для показа: без лишних пробелов, регистр сохраняется.</summary>
    public static string Display(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Имя тега пустое.", nameof(name));

        var collapsed = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Normalize(NormalizationForm.FormC);
    }

    /// <summary>Ключ для сравнения и уникальности: «Лаба», «лаба» и « ЛАБА » дают один и тот же ключ.</summary>
    public static string Normalize(string name) => Display(name).ToLowerInvariant();
}