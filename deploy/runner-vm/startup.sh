#!/bin/bash
# Runs on every boot of the runner VM (instance metadata "startup-script", set by provision.sh).
# Installs Docker once, adds swap, keeps repository code away from the metadata server, then runs the runner image
# named in metadata "prq-runner-image" with the token in "prq-runner-token". Workspaces and the npm cache live on the disk.
set -euo pipefail
md() { curl -fsS -H 'Metadata-Flavor: Google' "http://metadata.google.internal/computeMetadata/v1/$1"; }
log() { echo "prq-runner: $*" | tee /dev/ttyS0 >/dev/null || true; echo "prq-runner: $*"; }

IMAGE=$(md instance/attributes/prq-runner-image)
TOKEN=$(md instance/attributes/prq-runner-token)
NAME=$(md instance/name)
IP=$(md instance/network-interfaces/0/ip)
DATA=/var/lib/prq-runner

# Repository code runs in containers: they must not reach the metadata server (Google credentials, the runner token).
# The rule is in place before Docker starts any container, on every boot.
mkdir -p /etc/systemd/system/docker.service.d
cat > /etc/systemd/system/docker.service.d/prq-metadata.conf <<'EOF'
[Service]
ExecStartPre=/bin/sh -c 'iptables -C FORWARD -d 169.254.169.254 -j DROP 2>/dev/null || iptables -I FORWARD -d 169.254.169.254 -j DROP'
EOF

if ! command -v docker >/dev/null; then
  log "installing Docker"
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -q
  apt-get install -y -q docker.io
fi
systemctl daemon-reload
systemctl enable docker >/dev/null 2>&1
systemctl restart docker
iptables -C DOCKER-USER -d 169.254.169.254 -j DROP 2>/dev/null || iptables -I DOCKER-USER -d 169.254.169.254 -j DROP

# 2 GB swap: 4 GB of memory is enough for one app, but npm install and a dev server's first compile peak above it.
if ! swapon --show | grep -q .; then
  [ -f /swapfile ] || { fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile >/dev/null; }
  swapon /swapfile
  sysctl -qw vm.swappiness=20
fi

mkdir -p "$DATA"
# Keep the 10 GB disk usable: drop old images and, when it is over 85% full, the dependency caches.
docker image prune -af --filter "until=24h" >/dev/null 2>&1 || true
if [ "$(df --output=pcent / | tail -1 | tr -dc 0-9)" -gt 85 ]; then
  log "disk over 85%: clearing caches"
  rm -rf "$DATA"/.cache 2>/dev/null || true
fi

# Options of the runner container. Bump RUN_CONFIG when they change, so the next boot recreates the container.
# SYS_ADMIN lets the runner give each workspace its own network namespace (unshare -n; Docker's default seccomp profile
# allows it with this capability); NET_ADMIN brings loopback up inside it. Commands of repository code drop both: they run
# as an unprivileged per-workspace uid.
RUN_CONFIG=netns-1
CURRENT="$(docker inspect -f '{{.Config.Image}} {{index .Config.Labels "prq-runner-config"}}' prq-runner 2>/dev/null || true)"
if [ "$CURRENT" != "$IMAGE $RUN_CONFIG" ]; then
  log "pulling $IMAGE"
  md "instance/service-accounts/default/token" | python3 -c 'import json,sys; print(json.load(sys.stdin)["access_token"])' \
    | docker login -u oauth2accesstoken --password-stdin "https://${IMAGE%%/*}" >/dev/null
  docker pull -q "$IMAGE" >/dev/null
  docker rm -f prq-runner >/dev/null 2>&1 || true
  docker run -d --name prq-runner --restart unless-stopped \
    --label "prq-runner-config=$RUN_CONFIG" \
    --cap-add SYS_ADMIN --cap-add NET_ADMIN \
    -p "$IP:8080:8080" \
    -e Runner__Sandbox=linux \
    -e Runner__Service__Token="$TOKEN" -e Runner__Id="vm:$NAME" \
    -e Runner__CacheMaxMb=1500 -e Runner__CacheEntries=3 \
    -v "$DATA:/tmp/prq-runner" \
    --log-opt max-size=20m --log-opt max-file=2 \
    "$IMAGE" >/dev/null
  docker logout "https://${IMAGE%%/*}" >/dev/null 2>&1 || true
else
  docker start prq-runner >/dev/null 2>&1 || true
fi

for _ in $(seq 1 60); do
  if health=$(curl -fsS "http://$IP:8080/healthz" 2>/dev/null); then
    # The API only uses a runner that isolates each workspace's network; say so here instead of on the first session.
    if grep -q '"isolation":"linux"' <<<"$health"; then log "ready"; exit 0; fi
    log "runner started without network isolation: $health"; exit 1
  fi
  sleep 2
done
log "runner did not answer"; exit 1
