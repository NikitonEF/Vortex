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

        // Журнал операций. Допустимые значения kind и status проверяются в коде (OperationKind, OperationStatus),
        // а не CHECK-ами: в SQLite CHECK нельзя изменить без пересоздания таблицы.
        new Migration(2, "operations", """
            CREATE TABLE operations (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                kind          TEXT    NOT NULL,            -- import (позже: delete_original ...)
                status        TEXT    NOT NULL DEFAULT 'started',  -- started / completed / undone / failed
                batch_id      TEXT,                        -- общий id пакетного импорта
                started_at    TEXT    NOT NULL,
                finished_at   TEXT,
                source_path   TEXT,                        -- откуда взяли файл
                file_id       INTEGER REFERENCES files(id) ON DELETE SET NULL,
                rel_path      TEXT,                        -- где лежит копия (от Library)
                content_hash  TEXT,                        -- SHA-256 копии на момент импорта
                note          TEXT                         -- ошибка или пояснение
            );
            CREATE INDEX ix_operations_batch  ON operations(batch_id);
            CREATE INDEX ix_operations_status ON operations(status);
            """),

        new Migration(3, "operations_parent", """
            ALTER TABLE operations ADD COLUMN parent_id INTEGER REFERENCES operations(id) ON DELETE SET NULL;
            CREATE INDEX ix_operations_parent ON operations(parent_id);
            """),

        // Нормализованное имя тега: без лишних пробелов, в нижнем регистре (в том числе кириллица).
        // UNIQUE на name в SQLite различает регистр, поэтому уникальность держим по name_norm.
        new Migration(4, "tags_name_norm", """
            ALTER TABLE tags ADD COLUMN name_norm TEXT;
            CREATE UNIQUE INDEX ux_tags_name_norm ON tags(name_norm);
            """),

        // Быстрый поиск файлов с тем же размером: первый фильтр при проверке дубликатов
        new Migration(5, "files_size_index", """
            CREATE INDEX ix_files_size ON files(size_bytes);
            """),

        // Журнал поисков для исследования: размер индекса, число просмотренных узлов и высота дерева.
        // Время зависит от машины, а число шагов нет, поэтому именно оно годится для сравнения BST и AVL.
        new Migration(6, "search_log_research", """
            ALTER TABLE search_log ADD COLUMN index_size INTEGER;
            ALTER TABLE search_log ADD COLUMN steps INTEGER;
            ALTER TABLE search_log ADD COLUMN tree_height INTEGER;
            CREATE INDEX ix_search_log_ts ON search_log(ts);
            """),
    };
}