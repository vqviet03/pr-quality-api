#!/usr/bin/env bash
# Creates or updates the Spot runner VM (2 vCPU, 4 GB, 10 GB disk). Run by the deploy workflow on every deploy; safe to re-run.
# Needs deploy/runner-vm/setup-gcp.sh to have been run once by a project owner.
#
#   PROJECT=... REGION=... IMAGE=<runner image> bash deploy/runner-vm/provision.sh [output-file]
#
# The VM is created once and kept (disk retained, Spot, stopped by Google = STOP, never deleted). Each deploy only points its
# metadata at the new runner image; the VM pulls it the next time it boots (the API stops it after 15 idle minutes).
# Writes the API's settings (Runner__Vm__*) as KEY=value lines to the output file (default: stdout). The token stays there.
#
# Optional: ZONE (default: the API VM's zone), PRQ_RUNNER_VM (prq-runner-vm), PRQ_RUNNER_MACHINE (e2-custom-2-4096),
# PRQ_RUNNER_DISK_GB (10), PRQ_RUNNER_SPOT (true).
set -euo pipefail

: "${PROJECT:?}" "${REGION:?}" "${IMAGE:?}"
OUT=${1:-/dev/stdout}
NAME=${PRQ_RUNNER_VM:-prq-runner-vm}
MACHINE=${PRQ_RUNNER_MACHINE:-e2-custom-2-4096}
DISK_GB=${PRQ_RUNNER_DISK_GB:-10}
SPOT=${PRQ_RUNNER_SPOT:-true}
SA="prq-runner-vm@$PROJECT.iam.gserviceaccount.com"
HERE=$(cd "$(dirname "$0")" && pwd)

ZONE=${ZONE:-$(gcloud compute instances list --project "$PROJECT" --filter "name=prq" --format 'value(zone.basename())' | head -1)}
ZONE=${ZONE:-$REGION-b}
ADDRESS=$(gcloud compute addresses describe "$NAME-internal" --project "$PROJECT" --region "$REGION" --format 'value(address)' 2>/dev/null) \
  || { echo "::error::No private address $NAME-internal. Run deploy/runner-vm/setup-gcp.sh $PROJECT $REGION once (project owner)." >&2; exit 1; }

if gcloud compute instances describe "$NAME" --project "$PROJECT" --zone "$ZONE" >/dev/null 2>&1; then
  TOKEN=$(gcloud compute instances describe "$NAME" --project "$PROJECT" --zone "$ZONE" \
    --format 'value(metadata.items.filter(key:prq-runner-token).extract(value).flatten())')
  [ -n "$TOKEN" ] || TOKEN=$(openssl rand -hex 32)
  OLD_SCRIPT=$(gcloud compute instances describe "$NAME" --project "$PROJECT" --zone "$ZONE" \
    --format 'value(metadata.items.filter(key:startup-script).extract(value).flatten())')
  echo "› Updating $NAME ($ZONE): runner image and startup script" >&2
  gcloud compute instances add-metadata "$NAME" --project "$PROJECT" --zone "$ZONE" \
    --metadata "prq-runner-image=$IMAGE,prq-runner-token=$TOKEN" --metadata-from-file "startup-script=$HERE/startup.sh" >/dev/null
  # The startup script only runs at boot. When it changed, a running VM keeps the old container settings until it
  # restarts: stop it now (the API starts it again for the next session, which then runs the new script).
  STATUS=$(gcloud compute instances describe "$NAME" --project "$PROJECT" --zone "$ZONE" --format 'value(status)')
  if [ "$STATUS" = RUNNING ] && [ "$OLD_SCRIPT" != "$(cat "$HERE/startup.sh")" ]; then
    echo "› Startup script changed: stopping $NAME so its next start applies it" >&2
    gcloud compute instances stop "$NAME" --project "$PROJECT" --zone "$ZONE" --quiet >/dev/null
  fi
else
  TOKEN=$(openssl rand -hex 32)
  echo "› Creating $NAME ($MACHINE, ${DISK_GB} GB, spot=$SPOT, $ZONE)" >&2
  SCHED=()
  [ "$SPOT" = true ] && SCHED=(--provisioning-model SPOT --instance-termination-action STOP)
  gcloud compute instances create "$NAME" --project "$PROJECT" --zone "$ZONE" \
    --machine-type "$MACHINE" "${SCHED[@]}" \
    --image-family debian-12 --image-project debian-cloud \
    --boot-disk-size "${DISK_GB}GB" --boot-disk-type pd-balanced --no-boot-disk-auto-delete \
    --network default --subnet default --private-network-ip "$ADDRESS" --network-tier STANDARD \
    --tags "$NAME" --labels prq-runner=managed \
    --service-account "$SA" --scopes cloud-platform \
    --metadata "prq-runner-image=$IMAGE,prq-runner-token=$TOKEN" --metadata-from-file "startup-script=$HERE/startup.sh" >/dev/null
  echo "› Waiting for the first boot (Docker install and image pull take a few minutes)" >&2
  for _ in $(seq 1 90); do
    out=$(gcloud compute instances get-serial-port-output "$NAME" --project "$PROJECT" --zone "$ZONE" 2>/dev/null || true)
    if grep -q "prq-runner: ready" <<<"$out"; then READY=1; break; fi
    if grep -qE "prq-runner: (runner did not answer|runner started without network isolation)" <<<"$out"; then break; fi
    sleep 10
  done
  [ "${READY:-}" = 1 ] || { echo "::error::Runner VM did not become ready; see: gcloud compute instances get-serial-port-output $NAME --zone $ZONE" >&2; exit 1; }
  echo "› Ready; the API stops it when idle" >&2
fi

[ -n "${GITHUB_ACTIONS:-}" ] && echo "::add-mask::$TOKEN"
{
  echo "Runner__Vm__Enabled=true"
  echo "Runner__Vm__Primary=true"
  echo "Runner__Vm__Project=$PROJECT"
  echo "Runner__Vm__Zone=$ZONE"
  echo "Runner__Vm__Instance=$NAME"
  echo "Runner__Vm__Url=http://$ADDRESS:8080"
  echo "Runner__Vm__Token=$TOKEN"
  echo "Runner__Vm__ServiceAccount=$SA"
  echo "Runner__Vm__AllowExternalIp=true"
  echo "Runner__Vm__MaxDiskGb=$DISK_GB"
  echo "Runner__Vm__IdleMinutes=15"
  echo "Runner__Vm__MaxSessions=2"
} > "$OUT"
