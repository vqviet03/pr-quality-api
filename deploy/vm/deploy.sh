#!/usr/bin/env bash
# Runs on the VM (user "deploy"). Loads a release built by GitHub Actions (image + compose files), swaps the
# containers, waits until the app is healthy and rolls back to the previous release when it is not.
# Nothing is compiled here: an e2-micro has 1 GB of memory.
#
#   deploy.sh <release.tgz> <release-id>   deploy a new release (called by the GitHub deploy workflow)
#   deploy.sh --restart                    re-create the containers of the current release (after editing .env)
set -euo pipefail

ROOT=${PRQ_ROOT:-/opt/prq}
KEEP=3
HEALTH_TRIES=${PRQ_HEALTH_TRIES:-60}   # x 5 s
exec 9>"$ROOT/.deploy.lock"
flock 9
cd "$ROOT"
[ -s .env ] || { echo "$ROOT/.env is missing" >&2; exit 1; }

compose() { local dir=$1; shift; PRQ_IMAGE_TAG=$(cat "$dir/RELEASE") docker compose -p prq -f "$dir/deploy/vm/compose.yaml" "$@"; }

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
  local key domain
  for key in PRQ_DOMAIN PRQ_API_DOMAIN; do
    domain=$(grep -E "^$key=" .env | cut -d= -f2- || true)
    [ -n "$domain" ] || continue
    if curl -fs --max-time 15 "https://$domain/healthz" >/dev/null; then echo "Public check OK: https://$domain"
    else echo "::warning::https://$domain/healthz is not reachable yet (DNS or certificate?)"; fi
  done
}

if [ "${1:-}" = "--restart" ]; then
  compose "$ROOT/current" up -d --remove-orphans
  wait_healthy "$ROOT/current" || { compose "$ROOT/current" logs --tail 100 app; exit 1; }
  check_public
  exit 0
fi

BUNDLE=${1:?usage: deploy.sh <release.tgz> <release-id> | --restart}
ID=${2:?release id required}
REL="$ROOT/releases/$ID"
PREV=$(readlink "$ROOT/current" 2>/dev/null || true)

rm -rf "$REL" && mkdir -p "$REL"
tar -xzf "$BUNDLE" -C "$REL"
rm -f "$BUNDLE"
echo "$ID" > "$REL/RELEASE"
ln -sf "$ROOT/.env" "$REL/deploy/vm/.env"

echo "Loading image prq-api:$ID"
gunzip -c "$REL/image.tar.gz" | docker load
docker tag prq-api:build "prq-api:$ID"
docker rmi prq-api:build >/dev/null
rm -f "$REL/image.tar.gz"

ln -sfn "$REL" "$ROOT/current"
compose "$REL" up -d --remove-orphans
if wait_healthy "$REL"; then
  echo "Release $ID is healthy"
  check_public
  # Release ids start with a UTC timestamp, so name order is age order. Keep the newest releases and their images.
  for old in $(find "$ROOT/releases" -mindepth 1 -maxdepth 1 -type d | sort -r | tail -n +$((KEEP + 1))); do
    docker rmi "prq-api:$(basename "$old")" >/dev/null 2>&1 || true
    rm -rf "$old"
  done
  docker image prune -f >/dev/null
  exit 0
fi

echo "::error::Release $ID did not become healthy"
compose "$REL" logs --tail 150 app || true
if [ -n "$PREV" ] && [ -d "$PREV" ] && docker image inspect "prq-api:$(cat "$PREV/RELEASE" 2>/dev/null)" >/dev/null 2>&1; then
  echo "Rolling back to $(basename "$PREV")"
  ln -sfn "$PREV" "$ROOT/current"
  compose "$PREV" up -d --remove-orphans
  wait_healthy "$PREV" && echo "Rolled back to $(basename "$PREV")"
fi
exit 1
