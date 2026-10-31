-- User preferences (Ayarlar), one JSON document per key; key 'app' holds AppSettings.

CREATE TABLE settings (
    key   TEXT NOT NULL PRIMARY KEY,
    value TEXT NOT NULL
);
