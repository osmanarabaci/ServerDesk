# Docker-over-SSH test target (F4)

Alpine with OpenSSH and the Docker CLI on 127.0.0.1:2223, user `dev`, key auth only. The host's
Docker socket is mounted, so this container can control the Docker on this machine: keep it bound
to 127.0.0.1 and use the throwaway key below only. `dev` is not in the socket's group and may run
`docker` only through passwordless sudo, which exercises the app's sudo fallback. User `nodocker` (same key) has no Docker rights at all.

```sh
cd tests/docker/docker-ssh
mkdir -p .keys && ssh-keygen -q -t ed25519 -N "" -C serverdesk-test-docker -f .keys/id_ed25519   # once; gitignored
docker compose up -d --build
```

The tests skip when the key or the container is missing.
