using Microsoft.Data.Sqlite;
using Vortex.Data;
using Xunit;

namespace Vortex.Tests;

public class DatabaseTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-db-" + Guid.NewGuid().ToString("N"));
    private string DbFile => Path.Combine(_tmp, "vortex.db");
    private static int Latest => Migrations.All.Max(m => m.Version);

    public DatabaseTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Initialize_CreatesAllTables()
    {
        var db = new VortexDatabase(DbFile);
        Assert.Equal(Latest, db.Initialize());

        using var c = db.OpenConnection();
        foreach (var table in new[] { "files", "tags", "file_tags", "search_log", "operations", "schema_version" })
            Assert.Equal(1, Scalar(c, $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{table}'"));
    }

    [Fact]
    public void Initialize_Twice_DoesNotBreakAndKeepsData()
    {
        var db = new VortexDatabase(DbFile);
        db.Initialize();

        using (var c = db.OpenConnection())
            Exec(c, "INSERT INTO files (name, rel_path, added_at) VALUES ('a.txt', 'a.txt', '2026-01-01T00:00:00Z')");

        Assert.Equal(Latest, new VortexDatabase(DbFile).Initialize());

        using var c2 = db.OpenConnection();
        Assert.Equal(1, Scalar(c2, "SELECT COUNT(*) FROM files"));
        Assert.Equal(Latest, Scalar(c2, "SELECT COUNT(*) FROM schema_version"));
    }

    [Fact]
    public void Migrate_AppliesOnlyNewMigrations()
    {
        var db = new VortexDatabase(DbFile);
        db.Initialize();

        var next = Latest + 1;
        var extra = new List<Migration>(Migrations.All)
        {
            new(next, "test", "CREATE TABLE extra_test (id INTEGER PRIMARY KEY);")
        };

        using var c = db.OpenConnection();
        Assert.Equal(next, Migrator.Migrate(c, extra));
        Assert.Equal(next, Migrator.Migrate(c, extra)); // второй раз ничего не меняет
        Assert.Equal(next, Scalar(c, "SELECT COUNT(*) FROM schema_version"));
    }

    [Fact]
    public void Migrate_RollsBackBrokenMigration()
    {
        var db = new VortexDatabase(DbFile);
        db.Initialize();

        var broken = new List<Migration>(Migrations.All)
        {
            new(Latest + 1, "broken", "CREATE TABLE ok_table (id INTEGER); THIS IS NOT SQL;")
        };

        using var c = db.OpenConnection();
        Assert.ThrowsAny<Exception>(() => Migrator.Migrate(c, broken));

        Assert.Equal(Latest, Migrator.CurrentVersion(c));
        Assert.Equal(0, Scalar(c, "SELECT COUNT(*) FROM sqlite_master WHERE name='ok_table'"));
    }

    [Fact]
    public void Initialize_ThrowsForDatabaseFromNewerVersion()
    {
        var db = new VortexDatabase(DbFile);
        db.Initialize();

        using (var c = db.OpenConnection())
            Exec(c, "INSERT INTO schema_version (version, applied_at) VALUES (999, '2030-01-01T00:00:00Z')");

        Assert.Throws<InvalidOperationException>(() => new VortexDatabase(DbFile).Initialize());
    }

    [Fact]
    public void DeletingFile_CascadesToFileTags()
    {
        var db = new VortexDatabase(DbFile);
        db.Initialize();

        using var c = db.OpenConnection();
        Exec(c, "INSERT INTO files (id, name, rel_path, added_at) VALUES (1, 'a.jpg', 'a.jpg', '2026-01-01T00:00:00Z')");
        Exec(c, "INSERT INTO tags (id, name) VALUES (1, 'Изображение')");
        Exec(c, "INSERT INTO file_tags (file_id, tag_id) VALUES (1, 1)");

        Exec(c, "DELETE FROM files WHERE id = 1");

        Assert.Equal(0, Scalar(c, "SELECT COUNT(*) FROM file_tags"));
    }

    [Fact]
    public void InvalidPinState_IsRejected()
    {
        var db = new VortexDatabase(DbFile);
        db.Initialize();

        using var c = db.OpenConnection();
        Assert.Throws<SqliteException>(() =>
            Exec(c, "INSERT INTO files (name, rel_path, added_at, pin_state) VALUES ('a', 'a', '2026-01-01T00:00:00Z', 'oops')"));
    }
}