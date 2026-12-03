#!/usr/bin/env bash
# Creates or updates the Spot runner VM (2 vCPU, 4 GB, 10 GB disk). Run by the deploy workflow on every deploy; safe to re-run.
# Needs deploy/runner-vm/setup-gcp.sh to have been run once by a project owner.
#
#   PROJECT=... REGION=... IMAGE=<runner image> bash deploy/runner-vm/provision.sh [output-file]
#
# The VM is created once and kept (disk retained, Spot, stopped by Google = STOP, never deleted). Each deploy only points its
# metadata at the new runner image; the VM pulls it the next time it boots. Bootstrap changes are verified on the VM.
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
RELEASE=${IMAGE##*:}
VERIFY_BOOT=0
BOOTSTRAP_HASH=$(sha256sum "$HERE/startup.sh" | cut -d " " -f 1)
instance() { gcloud compute instances "$@" --project "$PROJECT" --zone "$ZONE"; }

ZONE=${ZONE:-$(gcloud compute instances list --project "$PROJECT" --filter "name=prq" --format 'value(zone.basename())' | head -1)}
ZONE=${ZONE:-$REGION-b}
ADDRESS=$(gcloud compute addresses describe "$NAME-internal" --project "$PROJECT" --region "$REGION" --format 'value(address)' 2>/dev/null) \
  || { echo "::error::No private address $NAME-internal. Run deploy/runner-vm/setup-gcp.sh $PROJECT $REGION once (project owner)." >&2; exit 1; }

if gcloud compute instances describe "$NAME" --project "$PROJECT" --zone "$ZONE" >/dev/null 2>&1; then
  METADATA=$(instance describe "$NAME" --format=json)
  metadata_value() {
    python3 -c '
import json, sys
items = json.load(sys.stdin).get("metadata", {}).get("items", [])
print(next((item["value"] for item in items if item["key"] == sys.argv[1]), ""))
' "$1" <<<"$METADATA"
  }
  TOKEN=$(metadata_value prq-runner-token)
  [ -n "$TOKEN" ] || TOKEN=$(openssl rand -hex 32)
  OLD_SCRIPT=$(metadata_value startup-script)
  VERIFIED_BOOTSTRAP=$(metadata_value prq-runner-verified-bootstrap)
  echo "› Updating $NAME ($ZONE): runner image and startup script" >&2
  gcloud compute instances add-metadata "$NAME" --project "$PROJECT" --zone "$ZONE" \
    --metadata "prq-runner-image=$IMAGE,prq-runner-token=$TOKEN" --metadata-from-file "startup-script=$HERE/startup.sh" >/dev/null
  if [ "$OLD_SCRIPT" != "$(cat "$HERE/startup.sh")" ] || [ "$VERIFIED_BOOTSTRAP" != "$BOOTSTRAP_HASH" ]; then
    VERIFY_BOOT=1
    STATUS=$(instance describe "$NAME" --format 'value(status)')
    if [ "$STATUS" != TERMINATED ]; then
      echo "› Restarting $NAME to verify the updated isolation bootstrap" >&2
      instance stop "$NAME" --quiet >/dev/null
    fi
    instance start "$NAME" --quiet >/dev/null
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
  VERIFY_BOOT=1
fi

if [ "$VERIFY_BOOT" = 1 ]; then
  echo "› Checking network isolation on $NAME for release $RELEASE" >&2
  READY=0
  for _ in $(seq 1 48); do
    out=$(instance get-serial-port-output "$NAME" --port 1 2>/dev/null || true)
    if grep -Fq "prq-runner: ready release=$RELEASE" <<<"$out"; then READY=1; break; fi
    if grep -Fq -e "prq-runner: isolation-failed release=$RELEASE" -e "prq-runner: startup-failed release=$RELEASE" <<<"$out"; then break; fi
    sleep 10
  done
  if [ "$READY" != 1 ]; then
    grep -F -e "prq-runner: isolation-failed release=$RELEASE" -e "prq-runner: startup-failed release=$RELEASE" <<<"$out" | tail -3 >&2 || true
    echo "::error::Runner VM did not verify Linux network isolation for release $RELEASE." >&2
    exit 1
  fi
  instance add-metadata "$NAME" --metadata "prq-runner-verified-bootstrap=$BOOTSTRAP_HASH" >/dev/null
  echo "› Runner VM verified Linux network isolation for release $RELEASE" >&2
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
