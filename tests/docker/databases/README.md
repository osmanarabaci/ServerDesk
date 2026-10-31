# Test databases (F4)

PostgreSQL 17, MySQL 8.4 and SQL Server 2022 for the database integration tests, on
127.0.0.1:15432 / 13306 / 11433. SQL Server is created by the tests (database `sdtest`), the
other two by `init/*.sql`.

```sh
cd tests/docker/databases
printf 'SD_TEST_DB_PASSWORD=%s\n' "Sd-$(openssl rand -hex 12)-Aa1" > .env   # once; gitignored
docker compose up -d
```

Tests read the password from this `.env` and skip when it or a database is missing. Throwaway
values only; never reuse a real password here.

All three serve TLS with self-signed certificates (PostgreSQL's is generated at container start),
so the tests exercise the app's certificate handling: PostgreSQL/MySQL are pinned on first use,
SQL Server needs the explicit "connect without verification" approval.
