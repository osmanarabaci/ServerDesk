CREATE TABLE musteriler (id serial PRIMARY KEY, ad text NOT NULL, sehir text, kayit date DEFAULT current_date);
INSERT INTO musteriler (ad, sehir) VALUES ('Ayşe Yılmaz', 'İstanbul'), ('Çağrı Öztürk', 'İzmir'), ('Gülşen Ünal', NULL);
CREATE VIEW istanbul AS SELECT * FROM musteriler WHERE sehir = 'İstanbul';
