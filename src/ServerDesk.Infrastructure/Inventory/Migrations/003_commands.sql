-- Command Center: favorites, templates, history and user critical-command patterns.
-- History keeps the command text and result only; output is never stored.

CREATE TABLE saved_commands (
    id         TEXT    NOT NULL PRIMARY KEY,
    kind       INTEGER NOT NULL CHECK (kind IN (0, 1)), -- 0 favorite, 1 template
    name       TEXT    NOT NULL,
    command    TEXT    NOT NULL,
    created_at TEXT    NOT NULL
);

CREATE UNIQUE INDEX ux_saved_commands_kind_command ON saved_commands (kind, command);

-- server_id has no foreign key: history outlives deleted servers (server_name keeps the label).
CREATE TABLE command_history (
    id          INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    server_id   TEXT    NULL,
    server_name TEXT    NOT NULL,
    command     TEXT    NOT NULL,
    source      INTEGER NOT NULL CHECK (source IN (0, 1)), -- 0 Command Center, 1 interactive
    exit_code   INTEGER NULL,
    confirmed   INTEGER NOT NULL DEFAULT 0 CHECK (confirmed IN (0, 1)),
    at          TEXT    NOT NULL
);

CREATE TABLE critical_patterns (
    id         TEXT NOT NULL PRIMARY KEY,
    pattern    TEXT NOT NULL,
    created_at TEXT NOT NULL
);

CREATE UNIQUE INDEX ux_critical_patterns_pattern ON critical_patterns (pattern COLLATE NOCASE);

INSERT INTO saved_commands (id, kind, name, command, created_at) VALUES
    ('7c1e0b52-3f4a-4d6e-9a01-000000000001', 1, 'Servis logları', 'journalctl -u ${servis} -n ${satir} --no-pager', '2026-10-31T00:00:00.0000000+00:00'),
    ('7c1e0b52-3f4a-4d6e-9a01-000000000002', 1, 'Servisi yeniden başlat', 'sudo systemctl restart ${servis}', '2026-10-31T00:00:00.0000000+00:00'),
    ('7c1e0b52-3f4a-4d6e-9a01-000000000003', 1, 'Pod logları', 'kubectl logs ${pod} -n ${ns} --tail=${satir}', '2026-10-31T00:00:00.0000000+00:00'),
    ('7c1e0b52-3f4a-4d6e-9a01-000000000004', 1, 'Uzak sunucuya ping', 'ping -c 4 ${host}', '2026-10-31T00:00:00.0000000+00:00');
