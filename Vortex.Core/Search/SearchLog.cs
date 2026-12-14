using System.Globalization;
using System.Text;
using System.Text.Json;
using Vortex.Data;

namespace Vortex.Core.Search;

/// <summary>Одна запись журнала поисков.</summary>
public sealed record SearchLogEntry(
    string Query,
    string Method,
    double ElapsedMs,
    int ResultCount,
    IReadOnlyList<long> ResultIds,
    int IndexSize,
    int Steps,
    int TreeHeight)
{
    /// <summary>Запись по результату поиска тегов: размер индекса, число просмотренных узлов, высота дерева.</summary>
    public static SearchLogEntry From(string query, TagSearchResult result, TagIndex index)
        => new(query, result.Method, result.ElapsedMs, result.Hits.Count,
            result.Hits.Select(h => h.TagId).ToList(), index.TagCount, result.NodesVisited, index.MaxHeight);
}

public sealed record SearchLogRow(
    long Id,
    DateTime TimestampUtc,
    string Query,
    string Method,
    double ElapsedMs,
    int? LibrarySize,
    int ResultCount,
    string? ResultsJson,
    int? IndexSize,
    int? Steps,
    int? TreeHeight);

public sealed record MethodStats(string Method, int Count, double AvgMs, double MedianMs, double P95Ms, double MaxMs);

/// <summary>
/// Журнал поисков с первого дня: запрос, метод, время, нагрузка, результаты.
/// Это данные для исследовательской части диплома (сравнение методов поиска).
/// </summary>
public sealed class SearchLog
{
    public const int MaxStoredResultIds = 50;

    private readonly VortexDatabase _db;

    public SearchLog(VortexDatabase db) => _db = db;

    public long Record(SearchLogEntry entry, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(entry.Query))
            throw new ArgumentException("Пустой запрос в журнал не пишется.", nameof(entry));

        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO search_log (ts, query, method, elapsed_ms, library_size, result_count, results, index_size, steps, tree_height) " +
            "VALUES ($ts, $q, $m, $e, (SELECT COUNT(*) FROM files), $rc, $res, $is, $st, $th)";
        cmd.Parameters.AddWithValue("$ts", (utcNow ?? DateTime.UtcNow).ToString("O"));
        cmd.Parameters.AddWithValue("$q", entry.Query);
        cmd.Parameters.AddWithValue("$m", entry.Method);
        cmd.Parameters.AddWithValue("$e", entry.ElapsedMs);
        cmd.Parameters.AddWithValue("$rc", entry.ResultCount);
        cmd.Parameters.AddWithValue("$res", JsonSerializer.Serialize(entry.ResultIds.Take(MaxStoredResultIds)));
        cmd.Parameters.AddWithValue("$is", entry.IndexSize);
        cmd.Parameters.AddWithValue("$st", entry.Steps);
        cmd.Parameters.AddWithValue("$th", entry.TreeHeight);
        cmd.ExecuteNonQuery();

        using var last = conn.CreateCommand();
        last.CommandText = "SELECT last_insert_rowid()";
        return Convert.ToInt64(last.ExecuteScalar());
    }

    public int Count()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM search_log";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Последние записи, новые сверху.</summary>
    public IReadOnlyList<SearchLogRow> Recent(int limit = 100)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id, ts, query, method, elapsed_ms, library_size, result_count, results, index_size, steps, tree_height " +
            "FROM search_log ORDER BY id DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$l", limit);

        var rows = new List<SearchLogRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add(ReadRow(r));
        return rows;
    }

    /// <summary>Сводка по методам: сколько запросов, среднее, медиана, 95-й перцентиль (по ближайшему рангу), максимум.</summary>
    public IReadOnlyList<MethodStats> GetMethodStats()
    {
        var byMethod = new Dictionary<string, List<double>>();

        using (var conn = _db.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT method, elapsed_ms FROM search_log";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var method = r.GetString(0);
                if (!byMethod.TryGetValue(method, out var list)) byMethod[method] = list = new List<double>();
                list.Add(r.GetDouble(1));
            }
        }

        return byMethod
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv =>
            {
                var sorted = kv.Value.OrderBy(x => x).ToList();
                var n = sorted.Count;
                var median = n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
                var p95 = sorted[(int)Math.Ceiling(0.95 * n) - 1];
                return new MethodStats(kv.Key, n, sorted.Average(), median, p95, sorted[^1]);
            })
            .ToList();
    }

    /// <summary>
    /// Выгружает весь журнал в CSV (запятая-разделитель, точка в числах, UTF-8 с меткой BOM, чтобы Excel понимал кириллицу).
    /// Возвращает число выгруженных строк.
    /// </summary>
    public int ExportCsv(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("id,ts,query,method,elapsed_ms,library_size,index_size,steps,tree_height,result_count");

        var count = 0;
        using (var conn = _db.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, ts, query, method, elapsed_ms, library_size, index_size, steps, tree_height, result_count " +
                "FROM search_log ORDER BY id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                sb.Append(r.GetInt64(0).ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv(r.GetString(1))).Append(',')
                  .Append(Csv(r.GetString(2))).Append(',')
                  .Append(Csv(r.GetString(3))).Append(',')
                  .Append(r.GetDouble(4).ToString("0.######", CultureInfo.InvariantCulture)).Append(',')
                  .Append(Number(r, 5)).Append(',')
                  .Append(Number(r, 6)).Append(',')
                  .Append(Number(r, 7)).Append(',')
                  .Append(Number(r, 8)).Append(',')
                  .Append(Number(r, 9))
                  .AppendLine();
                count++;
            }
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return count;
    }

    private static string Number(Microsoft.Data.Sqlite.SqliteDataReader r, int i)
        => r.IsDBNull(i) ? "" : Convert.ToInt64(r.GetValue(i)).ToString(CultureInfo.InvariantCulture);

    private static string Csv(string value)
        => value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    private static SearchLogRow ReadRow(Microsoft.Data.Sqlite.SqliteDataReader r)
        => new(
            r.GetInt64(0),
            DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            r.GetString(2),
            r.GetString(3),
            r.GetDouble(4),
            r.IsDBNull(5) ? null : r.GetInt32(5),
            r.GetInt32(6),
            r.IsDBNull(7) ? null : r.GetString(7),
            r.IsDBNull(8) ? null : r.GetInt32(8),
            r.IsDBNull(9) ? null : r.GetInt32(9),
            r.IsDBNull(10) ? null : r.GetInt32(10));
}