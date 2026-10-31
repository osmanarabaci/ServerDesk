-- Command history also records database editor queries (source 2). SQLite cannot change a CHECK
-- constraint, so the table is rebuilt with its rows and ids.

CREATE TABLE command_history_new (
    id          INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    server_id   TEXT    NULL,
    server_name TEXT    NOT NULL,
    command     TEXT    NOT NULL,
    source      INTEGER NOT NULL CHECK (source IN (0, 1, 2)), -- 0 Command Center, 1 interactive, 2 database
    exit_code   INTEGER NULL,
    confirmed   INTEGER NOT NULL DEFAULT 0 CHECK (confirmed IN (0, 1)),
    at          TEXT    NOT NULL
);

INSERT INTO command_history_new (id, server_id, server_name, command, source, exit_code, confirmed, at)
SELECT id, server_id, server_name, command, source, exit_code, confirmed, at FROM command_history;

DROP TABLE command_history;
ALTER TABLE command_history_new RENAME TO command_history;
