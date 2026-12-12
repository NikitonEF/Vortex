using Vortex.Data;

namespace Vortex.Core.Search;

/// <summary>Строит индекс тегов из базы данных (при запуске и после изменений).</summary>
public sealed class TagIndexLoader
{
    private readonly VortexDatabase _db;

    public TagIndexLoader(VortexDatabase db) => _db = db;

    public TagIndex Load(Func<ITagTree>? treeFactory = null, string method = "bst")
    {
        var entries = new List<TagEntry>();

        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT t.id, t.name, ft.file_id " +
            "FROM tags t JOIN file_tags ft ON ft.tag_id = t.id " +
            "ORDER BY t.id, ft.file_id";

        long currentId = -1;
        string currentName = "";
        var files = new List<long>();

        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var tagId = r.GetInt64(0);
                if (tagId != currentId)
                {
                    if (currentId != -1) entries.Add(new TagEntry(currentId, currentName, files));
                    currentId = tagId;
                    currentName = r.GetString(1);
                    files = new List<long>();
                }
                files.Add(r.GetInt64(2));
            }
        }

        if (currentId != -1) entries.Add(new TagEntry(currentId, currentName, files));

        return TagIndex.Build(entries, treeFactory, method);
    }
}