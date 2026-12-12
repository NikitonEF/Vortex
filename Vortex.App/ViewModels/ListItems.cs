namespace Vortex.App.ViewModels;

/// <summary>Строка списка тегов. Id = null: «Все файлы».</summary>
public sealed record TagListItem(long? Id, string Title);

/// <summary>Строка списка файлов.</summary>
public sealed record FileListItem(long Id, string Name, string Details);