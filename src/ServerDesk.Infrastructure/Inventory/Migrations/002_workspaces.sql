-- Workspaces: saved arrangements of sessions. Ids only; secrets stay in the vault.

CREATE TABLE workspaces (
    id          TEXT    NOT NULL PRIMARY KEY,
    name        TEXT    NOT NULL,
    description TEXT    NULL,
    kind        INTEGER NOT NULL DEFAULT 0 CHECK (kind IN (0, 1)), -- 0 user, 1 last layout
    is_split    INTEGER NOT NULL DEFAULT 0 CHECK (is_split IN (0, 1)),
    updated_at  TEXT    NOT NULL
);

CREATE UNIQUE INDEX ux_workspaces_user_name ON workspaces (name COLLATE NOCASE) WHERE kind = 0;

-- endpoint_id has no foreign key on purpose: saving a server rewrites its endpoints (same ids),
-- which would cascade-delete workspace items. Missing endpoints are skipped when restoring.
CREATE TABLE workspace_items (
    workspace_id TEXT    NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
    position     INTEGER NOT NULL,
    server_id    TEXT    NOT NULL REFERENCES servers (id) ON DELETE CASCADE,
    endpoint_id  TEXT    NOT NULL,
    pane         INTEGER NOT NULL DEFAULT 0 CHECK (pane IN (0, 1)),
    is_active    INTEGER NOT NULL DEFAULT 0 CHECK (is_active IN (0, 1)),
    options      TEXT    NULL,
    PRIMARY KEY (workspace_id, position)
);

CREATE INDEX ix_workspace_items_server ON workspace_items (server_id);
