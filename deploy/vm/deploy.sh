#!/usr/bin/env bash
# Runs on the VM (user "deploy"). Builds a release, swaps the containers, waits until the app is healthy
# and rolls back to the previous release when it is not.
#
#   deploy.sh <bundle.tgz> <release-id>   deploy a new release (called by the GitHub deploy workflow)
#   deploy.sh --restart                   re-create the containers with the current image (after editing .env)
set -euo pipefail

ROOT=${PRQ_ROOT:-/opt/prq}
KEEP=3
HEALTH_TRIES=${PRQ_HEALTH_TRIES:-72}   # x 5 s
exec 9>"$ROOT/.deploy.lock"
flock 9
cd "$ROOT"
[ -s .env ] || { echo "$ROOT/.env is missing" >&2; exit 1; }

compose() { docker compose -p prq -f "$1/deploy/vm/compose.yaml" "${@:2}"; }

wait_healthy() {
  local dir=$1 id status
  for _ in $(seq 1 "$HEALTH_TRIES"); do
    id=$(compose "$dir" ps -q app || true)
    status=$([ -n "$id" ] && docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$id" 2>/dev/null || echo starting)
    [ "$status" = healthy ] && return 0
    sleep 5
  done
  return 1
}

check_public() {
  local domain
  domain=$(grep -E '^PRQ_DOMAIN=' .env | cut -d= -f2- || true)
  [ -n "$domain" ] || return 0
  if curl -fs --max-time 15 "https://$domain/healthz" >/dev/null; then echo "Public check OK: https://$domain"
  else echo "::warning::https://$domain/healthz is not reachable yet (DNS or certificate?)"; fi
}

if [ "${1:-}" = "--restart" ]; then
  compose "$ROOT/current" up -d --no-build --remove-orphans
  wait_healthy "$ROOT/current" || { compose "$ROOT/current" logs --tail 100 app; exit 1; }
  check_public
  exit 0
fi

BUNDLE=${1:?usage: deploy.sh <bundle.tgz> <release-id> | --restart}
ID=${2:?release id required}
REL="$ROOT/releases/$ID"
PREV=$(readlink "$ROOT/current" 2>/dev/null || true)

rm -rf "$REL" && mkdir -p "$REL"
tar -xzf "$BUNDLE" -C "$REL"
rm -f "$BUNDLE"
ln -sf "$ROOT/.env" "$REL/deploy/vm/.env"

# Build while the current release keeps serving.
docker image inspect prq:latest >/dev/null 2>&1 && docker tag prq:latest prq:previous
DOCKER_BUILDKIT=1 compose "$REL" build app

ln -sfn "$REL" "$ROOT/current"
compose "$REL" up -d --remove-orphans
if wait_healthy "$REL"; then
  echo "Release $ID is healthy"
  check_public
  # Release ids start with a UTC timestamp, so name order is age order.
  find "$ROOT/releases" -mindepth 1 -maxdepth 1 -type d | sort -r | tail -n +$((KEEP + 1)) | xargs -r rm -rf
  docker image prune -f >/dev/null
  exit 0
fi

echo "::error::Release $ID did not become healthy"
compose "$REL" logs --tail 150 app || true
if [ -n "$PREV" ] && [ -d "$PREV" ] && docker image inspect prq:previous >/dev/null 2>&1; then
  echo "Rolling back to $(basename "$PREV")"
  docker tag prq:previous prq:latest
  ln -sfn "$PREV" "$ROOT/current"
  compose "$PREV" up -d --no-build --remove-orphans
  wait_healthy "$PREV" && echo "Rolled back to $(basename "$PREV")"
fi
exit 1
