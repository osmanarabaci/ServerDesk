# Local SSH target for the terminal spike. Key auth only, no passwords.
FROM debian:bookworm-slim

RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      openssh-server vim nano htop less locales ncurses-term procps \
 && sed -i 's/^# *\(en_US.UTF-8\)/\1/; s/^# *\(tr_TR.UTF-8\)/\1/' /etc/locale.gen \
 && locale-gen \
 && echo "LANG=en_US.UTF-8" > /etc/default/locale \
 && rm -rf /var/lib/apt/lists/*

RUN useradd --create-home --shell /bin/bash dev \
 && mkdir -p /run/sshd /home/dev/.ssh \
 && chmod 700 /home/dev/.ssh \
 && chown dev:dev /home/dev/.ssh

COPY sshd_config /etc/ssh/sshd_config.d/spike.conf
# Public half of the gitignored spike key; sshd StrictModes needs dev-owned files.
COPY --chown=dev:dev --chmod=600 .keys/id_ed25519.pub /home/dev/.ssh/authorized_keys

EXPOSE 22
CMD ["/usr/sbin/sshd", "-D", "-e"]
