namespace Vortex.Core.Search;

/// <summary>Узел дерева: один тег и список файлов, у которых он есть.</summary>
public sealed class TagNode
{
    public TagNode(string key, string displayName, long tagId, List<long> fileIds)
    {
        Key = key;
        DisplayName = displayName;
        TagId = tagId;
        FileIds = fileIds;
    }

    /// <summary>Нормализованное имя (нижний регистр): по нему упорядочено дерево.</summary>
    public string Key { get; }

    /// <summary>Имя для показа (как первый раз написали).</summary>
    public string DisplayName { get; }

    public long TagId { get; }
    public List<long> FileIds { get; }

    public TagNode? Left { get; internal set; }
    public TagNode? Right { get; internal set; }
}

/// <summary>Общий интерфейс деревьев тегов: сейчас обычное BST, позже его можно заменить на AVL.</summary>
public interface ITagTree
{
    int Count { get; }

    /// <summary>Вставляет тег. Если такой ключ уже есть, дерево не меняется и возвращается существующий узел.</summary>
    TagNode Insert(string key, string displayName, long tagId, IEnumerable<long>? fileIds = null);

    /// <summary>Точный поиск. comparisons: сколько ключей сравнили по пути.</summary>
    TagNode? Find(string key, out int comparisons);

    /// <summary>Все теги, ключ которых начинается с prefix, по возрастанию ключа. visited: сколько узлов просмотрели.</summary>
    IReadOnlyList<TagNode> FindByPrefix(string prefix, out int visited);

    /// <summary>Высота дерева: число узлов на самом длинном пути от корня (пустое дерево 0).</summary>
    int Height();

    IEnumerable<TagNode> InOrder();
}

/// <summary>
/// Обычное (несбалансированное) бинарное дерево поиска. Написано вручную, без готовых коллекций.
/// Все операции итеративные: при вставке ключей по алфавиту дерево вырождается в цепочку,
/// и рекурсия на 10 000 узлов переполнила бы стек.
/// Ключи сравниваются посимвольно (Ordinal): результат не зависит от языка системы.
/// </summary>
public sealed class TagBst : ITagTree
{
    private TagNode? _root;

    public int Count { get; private set; }

    public TagNode? Root => _root;

    public TagNode Insert(string key, string displayName, long tagId, IEnumerable<long>? fileIds = null)
    {
        var node = new TagNode(key, displayName, tagId, fileIds is null ? new List<long>() : new List<long>(fileIds));

        if (_root is null)
        {
            _root = node;
            Count = 1;
            return node;
        }

        var current = _root;
        while (true)
        {
            var cmp = string.CompareOrdinal(key, current.Key);
            if (cmp == 0) return current;

            if (cmp < 0)
            {
                if (current.Left is null)
                {
                    current.Left = node;
                    Count++;
                    return node;
                }
                current = current.Left;
            }
            else
            {
                if (current.Right is null)
                {
                    current.Right = node;
                    Count++;
                    return node;
                }
                current = current.Right;
            }
        }
    }

    public TagNode? Find(string key, out int comparisons)
    {
        comparisons = 0;
        var current = _root;

        while (current is not null)
        {
            comparisons++;
            var cmp = string.CompareOrdinal(key, current.Key);
            if (cmp == 0) return current;
            current = cmp < 0 ? current.Left : current.Right;
        }

        return null;
    }

    public TagNode? Find(string key) => Find(key, out _);

    /// <summary>
    /// Ключи с общим началом образуют в дереве непрерывный диапазон. Идём по дереву слева направо,
    /// пропуская целые поддеревья вне диапазона: стоимость O(высота + число найденных).
    /// </summary>
    public IReadOnlyList<TagNode> FindByPrefix(string prefix, out int visited)
    {
        var result = new List<TagNode>();
        visited = 0;

        var stack = new Stack<TagNode>();
        var current = _root;

        while (current is not null || stack.Count > 0)
        {
            if (current is not null)
            {
                visited++;

                if (string.CompareOrdinal(current.Key, prefix) < 0)
                {
                    // Ключ меньше префикса: всё левое поддерево ещё меньше, совпадений там нет
                    current = current.Right;
                }
                else
                {
                    stack.Push(current);
                    current = current.Left;
                }
            }
            else
            {
                var node = stack.Pop();

                if (!node.Key.StartsWith(prefix, StringComparison.Ordinal))
                    break; // этот ключ уже за диапазоном, все следующие по порядку тоже

                result.Add(node);
                current = node.Right;
            }
        }

        return result;
    }

    public int Height()
    {
        if (_root is null) return 0;

        var height = 0;
        var stack = new Stack<(TagNode Node, int Depth)>();
        stack.Push((_root, 1));

        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            if (depth > height) height = depth;
            if (node.Left is not null) stack.Push((node.Left, depth + 1));
            if (node.Right is not null) stack.Push((node.Right, depth + 1));
        }

        return height;
    }

    public IEnumerable<TagNode> InOrder()
    {
        var stack = new Stack<TagNode>();
        var current = _root;

        while (current is not null || stack.Count > 0)
        {
            while (current is not null)
            {
                stack.Push(current);
                current = current.Left;
            }

            var node = stack.Pop();
            yield return node;
            current = node.Right;
        }
    }
}