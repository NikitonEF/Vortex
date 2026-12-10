using Microsoft.Data.Sqlite;

namespace Vortex.Data;

public sealed class VortexDatabase
{
    private readonly string _connectionString;

    public VortexDatabase(string filePath)
    {
        FilePath = filePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,   // в SQLite внешние ключи включаются отдельно для каждого соединения
            Pooling = false       // чтобы после Dispose файл не оставался заблокированным
        }.ToString();
    }

    public string FilePath { get; }

    /// <summary>Создаёт базу (если её нет) и применяет миграции. Безопасно вызывать при каждом запуске.</summary>
    public int Initialize()
    {
        using var conn = OpenConnection();

        // WAL: чтение не блокируется фоновой записью (импорт идёт параллельно с UI).
        // Режим сохраняется в самом файле базы.
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode = WAL;";
            cmd.ExecuteNonQuery();
        }

        return Migrator.Migrate(conn);
    }

    public SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();

        return conn;
    }
}