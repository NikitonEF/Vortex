using Microsoft.Data.Sqlite;

namespace Vortex.Data;

public static class Migrator
{
    /// <summary>Применяет недостающие миграции и возвращает текущую версию схемы.</summary>
    public static int Migrate(SqliteConnection conn, IReadOnlyList<Migration>? migrations = null)
    {
        migrations ??= Migrations.All;

        Exec(conn, null, """
            CREATE TABLE IF NOT EXISTS schema_version (
                version     INTEGER PRIMARY KEY,
                applied_at  TEXT NOT NULL
            );
            """);

        var current = CurrentVersion(conn);
        var latest = migrations.Count == 0 ? 0 : migrations.Max(m => m.Version);

        if (current > latest)
            throw new InvalidOperationException(
                $"База создана более новой версией Vortex (схема {current}, эта версия знает до {latest}). " +
                "Обновите приложение.");

        foreach (var m in migrations.Where(m => m.Version > current).OrderBy(m => m.Version))
        {
            using var tx = conn.BeginTransaction();
            Exec(conn, tx, m.Sql);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO schema_version (version, applied_at) VALUES ($v, $t)";
            cmd.Parameters.AddWithValue("$v", m.Version);
            cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();

            tx.Commit();
        }

        return CurrentVersion(conn);
    }

    public static int CurrentVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}