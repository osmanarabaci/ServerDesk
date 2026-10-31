# Vault file format (v1)

The vault (`*.sdvault`) holds ServerDesk secrets: passwords, SSH private keys and passphrases.
The server inventory lives in SQLite and refers to vault entries by id only.

The file is self-contained and platform-neutral: a vault created on macOS opens on Windows and
the other way round. `tests/ServerDesk.Infrastructure.Tests/TestData/v1-known.sdvault` is a fixed
sample that every platform's test run must open.

## Layout

All integers are little-endian.

| Offset | Size | Field | Value |
|---:|---:|---|---|
| 0 | 8 | magic | `SDVAULT\0` |
| 8 | 2 | format_version | `1` |
| 10 | 1 | kdf | `1` = Argon2id (v1.3) |
| 11 | 4 | kdf_memory_kib | default `65536` (64 MiB) |
| 15 | 4 | kdf_iterations | default `3` |
| 19 | 4 | kdf_parallelism | `1` |
| 23 | 16 | kdf_salt | random |
| 39 | 16 | vault_id | random, stable for the life of the vault |
| 55 | 12 | dek_nonce | random |
| 67 | 32 | wrapped_dek | AES-256-GCM ciphertext of the DEK |
| 99 | 16 | dek_tag | GCM tag |
| 115 | 12 | body_nonce | random, new on every save |
| 127 | n | body | AES-256-GCM ciphertext of the payload |
| 127+n | 16 | body_tag | GCM tag |

Bytes 0–114 are the header.

## Keys

```
KEK = Argon2id(password = UTF-8(NFC(master password)), salt = kdf_salt,
               m = kdf_memory_kib, t = kdf_iterations, p = kdf_parallelism, length = 32)
DEK = 32 random bytes, created with the vault

wrapped_dek = AES-256-GCM(key = KEK, nonce = dek_nonce, plaintext = DEK, aad = header[0..55))
body        = AES-256-GCM(key = DEK, nonce = body_nonce, plaintext = payload, aad = header[0..115))
```

- The master password is normalized to Unicode NFC before encoding, so the same password typed on
  macOS and Windows derives the same key.
- Changing the master password (or the KDF parameters) rewrites the header: new salt, new
  `dek_nonce`, same DEK. The body is re-encrypted with a new `body_nonce` because its AAD changed.
- Every save uses a fresh random `body_nonce`; with random 96-bit nonces a DEK stays well within
  GCM's safe number of encryptions for this use.
- A second wrapping of the same DEK (Touch ID, Windows Hello) can be added later without touching
  the body.

## Payload

UTF-8 JSON (schema 2):

```json
{
  "schema": 2,
  "credentials": [
    {
      "id": "0b9c…",
      "kind": "password",
      "label": "prd-app admin",
      "username": "admin",
      "password": "…",
      "privateKey": null,
      "passphrase": null,
      "createdAt": "2026-10-31T14:00:00+00:00",
      "updatedAt": "2026-10-31T14:00:00+00:00"
    }
  ],
  "knownHosts": [
    {
      "host": "10.0.0.244",
      "port": 22,
      "algorithm": "ssh-ed25519",
      "fingerprint": "SHA256:…",
      "trustedAt": "2026-10-31T14:00:00+00:00"
    }
  ]
}
```

`kind` is `password` or `sshKey`. `schema` versions the payload independently of
`format_version`, so either can migrate on its own.

| Schema | Change |
|---:|---|
| 1 | credentials |
| 2 | + `knownHosts`: SSH host keys and RDP certificates trusted on first use, keyed by host (lower-case), port and algorithm. A key that matches no entry for a host and port that has entries counts as changed, whatever its type. |

Readers accept schema 1 and 2; schema 1 reads as having no known hosts and is written back as 2.
A newer schema is rejected, so an older build never rewrites (and drops) data it does not know.

## Reading rules

| Condition | Result |
|---|---|
| Wrong magic | not a vault (`VaultFormatException`) |
| Unknown `format_version` or `kdf` | unsupported (`VaultFormatException`) |
| KDF parameters below 19 MiB / 2 passes, above 4 GiB / 100 passes, or `p` ≠ 1 | rejected (`VaultFormatException`), so a weakened file is never accepted |
| File shorter than header + nonce + tag, or larger than 64 MiB | corrupted (`VaultCorruptedException`) |
| `wrapped_dek` fails authentication | wrong password **or** tampered header — indistinguishable by design (`VaultPasswordException`) |
| `body` fails authentication, or payload is not valid JSON | corrupted (`VaultCorruptedException`); the backup can be opened |
| `schema` newer than this build knows (above 2) | unsupported (`VaultFormatException`) |

## Writing rules

1. Write the whole file to `<vault>.tmp` in the same folder (owner-only permissions on
   macOS/Linux), flush it to disk.
2. If the vault exists, replace it atomically and keep the previous file as `<vault>.bak`;
   otherwise move the temporary file into place.

A crash at any point leaves either the old vault or the new one, never a mix. A leftover `.tmp`
file is ignored and overwritten by the next save.

## Known limits (MVP)

- Keys are zeroed after use, but decrypted secrets are .NET strings and stay in managed memory
  until collected.
- Rename durability on macOS/Linux also depends on syncing the directory, which is not done.
- One process writes a vault at a time; concurrent writers are not coordinated.
