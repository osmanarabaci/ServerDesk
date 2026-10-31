SET NAMES utf8mb4;
CREATE TABLE musteriler (id int AUTO_INCREMENT PRIMARY KEY, ad varchar(100) NOT NULL, sehir varchar(50), kayit date) CHARACTER SET utf8mb4;
INSERT INTO musteriler (ad, sehir, kayit) VALUES ('Ayşe Yılmaz', 'İstanbul', CURDATE()), ('Çağrı Öztürk', 'İzmir', CURDATE()), ('Gülşen Ünal', NULL, CURDATE());
CREATE VIEW istanbul AS SELECT * FROM musteriler WHERE sehir = 'İstanbul';
