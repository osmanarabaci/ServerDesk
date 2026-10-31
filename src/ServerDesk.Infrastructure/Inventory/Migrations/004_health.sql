-- Health samples (agentless checks), kept for 24 hours. Times are UTC ISO 8601 so text order is time order.

CREATE TABLE health_samples (
    server_id      TEXT    NOT NULL REFERENCES servers (id) ON DELETE CASCADE,
    at             TEXT    NOT NULL,
    status         INTEGER NOT NULL CHECK (status IN (0, 1, 2, 3)),
    cpu            REAL    NULL,
    memory         REAL    NULL,
    disk           REAL    NULL,
    disk_mount     TEXT    NULL,
    load1          REAL    NULL,
    uptime_seconds INTEGER NULL,
    note           TEXT    NULL
);

CREATE INDEX ix_health_samples_at ON health_samples (at);
CREATE INDEX ix_health_samples_server_at ON health_samples (server_id, at);
