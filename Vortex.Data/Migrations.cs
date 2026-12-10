namespace Vortex.Data;

public sealed record Migration(int Version, string Name, string Sql);

/// <summary>
/// Все миграции схемы. ПРАВИЛО: применённую миграцию никогда не редактируем,
/// любое изменение схемы = новая миграция с номером на единицу больше.
/// Даты хранятся как текст ISO-8601 в UTC.
/// </summary>
public static class Migrations
{
    public static IReadOnlyList<Migration> All { get; } = new[]
    {
        new Migration(1, "initial", """
            CREATE TABLE files (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                name            TEXT    NOT NULL,
                rel_path        TEXT    NOT NULL UNIQUE,   -- путь относительно Library
                source          TEXT,                      -- откуда файл попал в Vortex
                size_bytes      INTEGER NOT NULL DEFAULT 0,
                content_hash    TEXT,                      -- SHA-256 (hex)
                added_at        TEXT    NOT NULL,
                last_opened     TEXT,                      -- последнее открытие в Vortex
                last_access_os  TEXT,                      -- последний доступ по данным Windows
                summary         TEXT,
                index_status    TEXT    NOT NULL DEFAULT 'pending',
                pin_state       TEXT    NOT NULL DEFAULT 'none'
                                CHECK (pin_state IN ('none', 'protected', 'working')),
                working_until   TEXT,
                dismissed       INTEGER NOT NULL DEFAULT 0 CHECK (dismissed IN (0, 1))
            );
            CREATE INDEX ix_files_hash ON files(content_hash);

            CREATE TABLE tags (
                id    INTEGER PRIMARY KEY AUTOINCREMENT,
                name  TEXT NOT NULL UNIQUE,
                kind  TEXT NOT NULL DEFAULT 'system'
                      CHECK (kind IN ('system', 'ai', 'user'))
            );

            CREATE TABLE file_tags (
                file_id     INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                tag_id      INTEGER NOT NULL REFERENCES tags(id)  ON DELETE CASCADE,
                source      TEXT    NOT NULL DEFAULT 'system'
                            CHECK (source IN ('system', 'ai', 'user')),
                confidence  REAL,
                PRIMARY KEY (file_id, tag_id)
            );
            CREATE INDEX ix_file_tags_tag ON file_tags(tag_id);

            CREATE TABLE search_log (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                ts            TEXT    NOT NULL,
                query         TEXT    NOT NULL,
                method        TEXT    NOT NULL,            -- bst / avl / fts / semantic / hybrid
                elapsed_ms    REAL    NOT NULL,
                library_size  INTEGER,                     -- нагрузка: сколько файлов было в базе
                result_count  INTEGER,
                results       TEXT                         -- id результатов, JSON
            );
            """),
    };
}