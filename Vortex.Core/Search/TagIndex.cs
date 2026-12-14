using System.Diagnostics;
using Vortex.Core.Tags;

namespace Vortex.Core.Search;

public sealed record TagEntry(long TagId, string Name, IReadOnlyList<long> FileIds);

public sealed record TagHit(long TagId, string Name, IReadOnlyList<long> FileIds)
{
    public int FileCount => FileIds.Count;
}

public sealed record TagSearchResult(IReadOnlyList<TagHit> Hits, string Method, double ElapsedMs, int NodesVisited);

/// <summary>
/// Поиск тегов в оперативной памяти на двух деревьях: кириллица и латиница (требование спецификации, п. 5.5).
/// В дерево кириллицы попадают теги, начинающиеся с кириллической буквы, во второе все остальные
/// (латиница, цифры, символы). Узел = тег и список file_id.
/// </summary>
public sealed class TagIndex
{
    private readonly string _method;

    public TagIndex(Func<ITagTree>? treeFactory = null, string method = "bst")
    {
        var factory = treeFactory ?? (() => new TagBst());
        Cyrillic = factory();
        Latin = factory();
        _method = method;
    }

    public ITagTree Cyrillic { get; }
    public ITagTree Latin { get; }

    public int TagCount => Cyrillic.Count + Latin.Count;

    /// <summary>Высота более высокого из двух деревьев (для журнала поисков и сравнения BST с AVL).</summary>
    public int MaxHeight => Math.Max(Cyrillic.Height(), Latin.Height());

    public static TagIndex Build(IEnumerable<TagEntry> entries, Func<ITagTree>? treeFactory = null, string method = "bst")
    {
        var index = new TagIndex(treeFactory, method);
        foreach (var entry in entries) index.Add(entry);
        return index;
    }

    public void Add(TagEntry entry)
    {
        var key = TagNames.Normalize(entry.Name);
        TreeFor(key).Insert(key, TagNames.Display(entry.Name), entry.TagId, entry.FileIds);
    }

    /// <summary>Точный поиск тега (без учёта регистра и лишних пробелов).</summary>
    public TagHit? Exact(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var key = TagNames.Normalize(name);
        var node = TreeFor(key).Find(key, out _);
        return node is null ? null : ToHit(node);
    }

    /// <summary>Теги, имя которых начинается с запроса. Дерево выбирается по первой букве запроса.</summary>
    public TagSearchResult Search(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new TagSearchResult(Array.Empty<TagHit>(), _method, 0, 0);

        var key = TagNames.Normalize(query);
        var start = Stopwatch.GetTimestamp();
        var nodes = TreeFor(key).FindByPrefix(key, out var visited);
        var hits = nodes.Select(ToHit).ToList();
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        return new TagSearchResult(hits, _method, elapsed, visited);
    }

    private ITagTree TreeFor(string key)
        => key.Length > 0 && IsCyrillic(key[0]) ? Cyrillic : Latin;

    public static bool IsCyrillic(char c) => c >= '\u0400' && c <= '\u04FF';

    private static TagHit ToHit(TagNode node) => new(node.TagId, node.DisplayName, node.FileIds);
}