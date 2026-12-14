using CommunityToolkit.Mvvm.ComponentModel;

namespace Vortex.App.ViewModels;

/// <summary>
/// Строка списка решений: подозрительная папка или дубликат. Skip = true: пропустить (по умолчанию «при сомнении пропускать»).
/// Key: путь папки или файла, по нему ядро понимает, к чему относится решение.
/// </summary>
public sealed partial class DecisionItem : ObservableObject
{
    public DecisionItem(string key, string title, string details1, string details2, bool skip)
    {
        Key = key;
        Title = title;
        Details1 = details1;
        Details2 = details2;
        _skip = skip;
    }

    public string Key { get; }
    public string Title { get; }
    public string Details1 { get; }
    public string Details2 { get; }

    [ObservableProperty]
    private bool _skip;
}