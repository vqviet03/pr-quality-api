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
RELEASE=${IMAGE##*:}
BOOT_ATTEMPT=$(md instance/attributes/prq-runner-boot-attempt 2>/dev/null || true)
STAGE=docker-setup
trap 'log "startup-failed release=$RELEASE attempt=$BOOT_ATTEMPT stage=$STAGE (exit $?)"' ERR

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

# 2 GB swap: a margin for npm install and a dev server's first compile running in several workspaces at once.
if ! swapon --show | grep -q .; then
  [ -f /swapfile ] || { fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile >/dev/null; }
  swapon /swapfile
  sysctl -qw vm.swappiness=20
fi

mkdir -p "$DATA"
# Keep the disk usable: drop old images and, when it is over 85% full, the dependency caches.
disk_pressure() { [ "$(df --output=pcent / | tail -1 | tr -dc 0-9)" -gt 85 ]; }
clear_cache() {
  log "disk over 85%: clearing caches"
  rm -rf "$DATA"/.cache 2>/dev/null || true
}
docker image prune -af --filter "until=24h" >/dev/null 2>&1 || true
if disk_pressure; then clear_cache; fi

# The runner container's AppArmor profile: Docker's docker-default with one change. docker-default denies every mount; this
# allows only what the runner needs to give each workspace a /proc that hides the other workspaces' processes: making the
# root of a workspace's own mount namespace private, then mounting a proc filesystem on /proc. Repository code cannot use
# them (it runs without capabilities), and everything else docker-default forbids stays forbidden.
mkdir -p /etc/apparmor.d
cat > /etc/apparmor.d/prq-runner <<'APPARMOR'
#include <tunables/global>

profile prq-runner flags=(attach_disconnected,mediate_deleted) {
  #include <abstractions/base>

  network,
  capability,
  file,
  umount,
  signal (receive) peer=unconfined,
  signal (receive) peer=runc,
  signal (receive) peer=crun,
  signal (send,receive) peer=prq-runner,

  deny @{PROC}/* w,
  deny @{PROC}/{[^1-9],[^1-9][^0-9],[^1-9s][^0-9y][^0-9s],[^1-9][^0-9][^0-9][^0-9/]*}/** w,
  deny @{PROC}/sys/[^k]** w,
  deny @{PROC}/sys/kernel/{?,??,[^s][^h][^m]**} w,
  deny @{PROC}/sysrq-trigger rwklx,
  deny @{PROC}/kcore rwklx,

  mount options=(rw, make-rprivate) -> /,
  mount options=(make-rprivate) -> /,
  mount fstype=proc -> /proc/,

  deny /sys/[^f]*/** wklx,
  deny /sys/f[^s]*/** wklx,
  deny /sys/fs/[^c]*/** wklx,
  deny /sys/fs/c[^g]*/** wklx,
  deny /sys/fs/cg[^r]*/** wklx,
  deny /sys/firmware/** rwklx,
  deny /sys/devices/virtual/powercap/** rwklx,
  deny /sys/kernel/security/** rwklx,

  ptrace (trace,read,tracedby,readby) peer=prq-runner,
}
APPARMOR
# Without AppArmor on this machine, or if the profile does not load, the runner starts as before: workspaces stay apart and
# agents simply get no commands of their own (the runner reports it).
APPARMOR_OPT=()
if [ -d /sys/kernel/security/apparmor ] && command -v apparmor_parser >/dev/null && apparmor_parser -r -W /etc/apparmor.d/prq-runner; then
  APPARMOR_OPT=(--security-opt apparmor=prq-runner)
else
  log 'runner AppArmor profile not loaded: agents get no commands of their own'
fi

# Options of the runner container. Bump RUN_CONFIG when they change, so the next boot recreates the container.
# SYS_ADMIN lets the runner give each workspace its own network namespace (unshare -n; Docker's default seccomp profile
# allows it with this capability); NET_ADMIN brings loopback up inside it. Commands of repository code drop both: they run
# as an unprivileged per-workspace uid.
STAGE=container-start
RUN_CONFIG=netns-5-proc
CURRENT="$(docker inspect -f '{{.Config.Image}} {{index .Config.Labels "prq-runner-config"}}' prq-runner 2>/dev/null || true)"
if [ "$CURRENT" != "$IMAGE $RUN_CONFIG" ]; then
  old_resolver=$(docker inspect -f '{{.ResolvConfPath}}' prq-runner 2>/dev/null || true)
  if [ -f "$old_resolver" ] && grep -Eq '^nameserver[[:space:]]+169\.254\.169\.254([[:space:]]|$)' "$old_resolver"; then
    log 'previous runner inherited its DNS resolver from the blocked GCE metadata address'
  fi
  # A legacy container can auto-start with Docker before this script has pulled the new release.
  # Withdraw it before pulling so callers cannot mistake its health response for the new runner.
  docker stop prq-runner >/dev/null 2>&1 || true
  log "pulling $IMAGE"
  md "instance/service-accounts/default/token" | python3 -c 'import json,sys; print(json.load(sys.stdin)["access_token"])' \
    | docker login -u oauth2accesstoken --password-stdin "https://${IMAGE%%/*}" >/dev/null
  docker rm -f prq-runner >/dev/null 2>&1 || true
  pull_runner() {
    if pull_error=$(docker pull -q "$IMAGE" 2>&1); then return 0; fi
    if grep -Fqi 'no space left on device' <<<"$pull_error"; then return 2; fi
    echo "Docker runner pull failed: $pull_error" >&2
    return 1
  }
  pull_status=0
  pull_runner || pull_status=$?
  if [ "$pull_status" = 2 ]; then
    # After removing the stopped runner container, discard unused runner releases, even recent ones.
    # The bind-mounted workspace and saved account configuration are independent of Docker images.
    log 'image pull ran out of disk space: clearing unused runner images and dependency caches'
    docker image ls --format '{{.Repository}}:{{.Tag}}' "${IMAGE%:*}" \
      | while IFS= read -r old; do
          if [ "$old" != "$IMAGE" ]; then docker image rm "$old" >/dev/null 2>&1 || true; fi
        done
    docker image prune -f >/dev/null 2>&1 || true
    rm -rf "$DATA"/.cache 2>/dev/null || true
    pull_status=0
    pull_runner || pull_status=$?
  fi
  if [ "$pull_status" = 2 ]; then
    log "disk-full release=$RELEASE attempt=$BOOT_ATTEMPT"
    exit 1
  fi
  [ "$pull_status" = 0 ]
  docker run -d --name prq-runner --restart on-failure:3 --user 0:0 \
    --label "prq-runner-config=$RUN_CONFIG" \
    --cap-add SYS_ADMIN --cap-add NET_ADMIN "${APPARMOR_OPT[@]}" \
    --dns 8.8.8.8 --dns 8.8.4.4 \
    -p "$IP:8080:8080" \
    -e Runner__Sandbox=linux \
    -e Runner__Service__Token="$TOKEN" -e Runner__Id="vm:$NAME" \
    -e Runner__CacheMaxMb=6000 -e Runner__CacheEntries=6 \
    -v "$DATA:/tmp/prq-runner" \
    --log-opt max-size=20m --log-opt max-file=2 \
    "$IMAGE" >/dev/null
  docker logout "https://${IMAGE%%/*}" >/dev/null 2>&1 || true
else
  docker start prq-runner >/dev/null 2>&1 || true
fi

# GCE's default resolver shares the metadata IP that the Docker firewall blocks. Check actual
# registry access with the same privilege drop as dependency commands and an empty npm cache.
probe_npm() {
  timeout 20s docker exec prq-runner setpriv --reuid=nobody --regid=nogroup --clear-groups \
    --bounding-set=-all --inh-caps=-all --ambient-caps=-all --no-new-privs sh -eu -c '
      scratch=$(mktemp -d)
      trap '\''rm -rf "$scratch"'\'' EXIT
      cd "$scratch"
      export HOME="$scratch"
      npm pack --dry-run --ignore-scripts --fetch-retries=0 --fetch-timeout=10000 --cache "$scratch/cache" \
        https://registry.npmjs.org/word-wrap/-/word-wrap-1.2.5.tgz
    '
}

STAGE=isolation-check
for _ in $(seq 1 60); do
  if health=$(curl -fsS --max-time 3 "http://$IP:8080/healthz" 2>/dev/null); then
    # The API only uses a runner that isolates each workspace's network; say so here instead of on the first session.
    if grep -q '"isolation":"linux"' <<<"$health"; then
      STAGE=dependency-registry
      for _ in 1 2; do
        if npm_output=$(probe_npm 2>&1); then
          log "npm registry download verified release=$RELEASE attempt=$BOOT_ATTEMPT"
          # Whether agents may run commands of their own here (the runner hides other workspaces' processes): on or off.
          if curl -fsS --max-time 5 -H "X-Runner-Token: $TOKEN" "http://$IP:8080/runner/v1/capabilities" 2>/dev/null | grep -q '"agentCommands":true'; then
            log "agent-commands=on release=$RELEASE attempt=$BOOT_ATTEMPT"
          else
            log "agent-commands=off release=$RELEASE attempt=$BOOT_ATTEMPT"
          fi
          log "ready release=$RELEASE attempt=$BOOT_ATTEMPT"
          exit 0
        fi
        sleep 2
      done
      npm_error=$(grep -m 1 -E '^npm (error|ERR!) code [A-Z0-9_]+' <<<"$npm_output" || true)
      log "startup-failed release=$RELEASE attempt=$BOOT_ATTEMPT stage=$STAGE ${npm_error:-npm tarball probe failed}"
      exit 1
    fi
    # Print only the kernel/tool diagnostic, never the token or the container environment.
    diagnostic=$(docker exec prq-runner unshare -n sh -c 'ip link set lo up' 2>&1) || true
    log "isolation-failed release=$RELEASE attempt=$BOOT_ATTEMPT ${diagnostic:0:300}"
    exit 1
  fi
  sleep 2
done
log "startup-failed release=$RELEASE attempt=$BOOT_ATTEMPT runner did not answer"; exit 1
