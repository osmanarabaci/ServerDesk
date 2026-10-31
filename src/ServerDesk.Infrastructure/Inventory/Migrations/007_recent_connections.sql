-- Connections the user opened (Dashboard "Son bağlantılar", Quick Connect suggestions).
-- Ids and time only: no credentials, no output. Rows of deleted servers are skipped on read.

CREATE TABLE recent_connections (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    server_id   TEXT    NOT NULL,
    endpoint_id TEXT,
    kind        INTEGER NOT NULL,
    at          TEXT    NOT NULL
);

CREATE INDEX recent_connections_at ON recent_connections (at DESC);
