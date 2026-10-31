# SSH target with the Docker CLI for the F4 Docker tests. The host's Docker socket is mounted;
# user dev is NOT in its group and may only run docker through passwordless sudo, so the
# app's "docker, then sudo -n docker" path is exercised. User nodocker has no Docker rights at all.
FROM alpine:3.22

RUN apk add --no-cache openssh-server docker-cli sudo bash \
 && adduser -D -s /bin/bash dev \
 && passwd -u dev >/dev/null 2>&1 || true \
 && echo 'dev ALL=(root) NOPASSWD: /usr/bin/docker' > /etc/sudoers.d/dev-docker \
 && adduser -D -s /bin/bash nodocker && passwd -u nodocker >/dev/null 2>&1 || true \
 && mkdir -p /home/nodocker/.ssh && chmod 700 /home/nodocker/.ssh && chown nodocker:nodocker /home/nodocker/.ssh \
 && chmod 440 /etc/sudoers.d/dev-docker \
 && ssh-keygen -A \
 && mkdir -p /home/dev/.ssh && chmod 700 /home/dev/.ssh && chown dev:dev /home/dev/.ssh

COPY sshd_config /etc/ssh/sshd_config.d/test.conf
COPY --chown=dev:dev --chmod=600 .keys/id_ed25519.pub /home/dev/.ssh/authorized_keys
# A second login without any Docker rights, for the "permission denied" path.
COPY --chown=nodocker:nodocker --chmod=600 .keys/id_ed25519.pub /home/nodocker/.ssh/authorized_keys

EXPOSE 22
CMD ["/usr/sbin/sshd", "-D", "-e"]
