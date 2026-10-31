-- Inventory schema v1. Ids are GUID text, timestamps ISO 8601 text (round-trip "O" format).
-- Name uniqueness uses NOCASE, which folds ASCII letters only.

CREATE TABLE groups (
    id         TEXT    NOT NULL PRIMARY KEY,
    parent_id  TEXT    NULL REFERENCES groups (id) ON DELETE RESTRICT,
    name       TEXT    NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0
);

-- Sibling names are unique; root groups (parent_id NULL) are siblings of each other.
CREATE UNIQUE INDEX ux_groups_parent_name ON groups (ifnull(parent_id, ''), name COLLATE NOCASE);

CREATE TABLE servers (
    id          TEXT    NOT NULL PRIMARY KEY,
    name        TEXT    NOT NULL,
    host        TEXT    NOT NULL,
    environment INTEGER NOT NULL DEFAULT 0 CHECK (environment BETWEEN 0 AND 4),
    os          INTEGER NOT NULL DEFAULT 0 CHECK (os BETWEEN 0 AND 2),
    group_id    TEXT    NULL REFERENCES groups (id) ON DELETE SET NULL,
    is_favorite INTEGER NOT NULL DEFAULT 0 CHECK (is_favorite IN (0, 1)),
    notes       TEXT    NULL,
    created_at  TEXT    NOT NULL,
    updated_at  TEXT    NOT NULL
);

CREATE UNIQUE INDEX ux_servers_name ON servers (name COLLATE NOCASE);
CREATE INDEX ix_servers_group ON servers (group_id);

CREATE TABLE tags (
    id    TEXT NOT NULL PRIMARY KEY,
    name  TEXT NOT NULL,
    color TEXT NULL
);

CREATE UNIQUE INDEX ux_tags_name ON tags (name COLLATE NOCASE);

CREATE TABLE server_tags (
    server_id TEXT NOT NULL REFERENCES servers (id) ON DELETE CASCADE,
    tag_id    TEXT NOT NULL REFERENCES tags (id) ON DELETE CASCADE,
    PRIMARY KEY (server_id, tag_id)
);

CREATE INDEX ix_server_tags_tag ON server_tags (tag_id);

-- credential_id refers to a vault credential; the vault is a separate file, so no foreign key.
CREATE TABLE endpoints (
    id            TEXT    NOT NULL PRIMARY KEY,
    server_id     TEXT    NOT NULL REFERENCES servers (id) ON DELETE CASCADE,
    protocol      INTEGER NOT NULL CHECK (protocol BETWEEN 1 AND 5),
    port          INTEGER NOT NULL CHECK (port BETWEEN 1 AND 65535),
    credential_id TEXT    NULL,
    options       TEXT    NULL
);

CREATE UNIQUE INDEX ux_endpoints_server_protocol_port ON endpoints (server_id, protocol, port);
