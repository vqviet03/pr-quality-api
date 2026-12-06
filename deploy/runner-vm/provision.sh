#!/usr/bin/env bash
# Creates or updates the runner VM (standard VM, 4 vCPU, 16 GB, 10 GB initial disk). Run by the deploy workflow on every deploy; safe to re-run.
# Needs deploy/runner-vm/setup-gcp.sh to have been run once by a project owner.
#
#   PROJECT=... REGION=... IMAGE=<runner image> bash deploy/runner-vm/provision.sh [output-file]
#
# The VM is created once and kept (disk retained, never deleted). Each deploy points its metadata at the new runner image, and
# brings an existing VM to the machine type, provisioning model and disk size below (stopping it once when they change). A new image or bootstrap is verified on the VM before the API is deployed.
# Writes the API's settings (Runner__Vm__*) as KEY=value lines to the output file (default: stdout). The token stays there.
#
# Optional: ZONE (default: the API VM's zone), PRQ_RUNNER_VM (prq-runner-vm), PRQ_RUNNER_MACHINE (e2-standard-4),
# PRQ_RUNNER_DISK_GB (10), PRQ_RUNNER_MAX_DISK_GB (20), PRQ_RUNNER_SPOT (false; true for a cheaper Spot VM Google may stop).
set -euo pipefail

: "${PROJECT:?}" "${REGION:?}" "${IMAGE:?}"
OUT=${1:-/dev/stdout}
NAME=${PRQ_RUNNER_VM:-prq-runner-vm}
MACHINE=${PRQ_RUNNER_MACHINE:-e2-standard-4}
DISK_GB=${PRQ_RUNNER_DISK_GB:-10}
MAX_DISK_GB=${PRQ_RUNNER_MAX_DISK_GB:-20}
if ! [[ "$DISK_GB" =~ ^[0-9]+$ && "$MAX_DISK_GB" =~ ^[0-9]+$ ]] || [ "$DISK_GB" -lt 10 ] || [ "$MAX_DISK_GB" -lt "$DISK_GB" ] || [ "$MAX_DISK_GB" -gt 20 ]; then
  echo 'Runner boot disk must start at 10 GB or more, with a limit from that size up to 20 GB.' >&2; exit 1
fi
SPOT=${PRQ_RUNNER_SPOT:-false}
WANT_MODEL=STANDARD; [ "$SPOT" = true ] && WANT_MODEL=SPOT
SA="prq-runner-vm@$PROJECT.iam.gserviceaccount.com"
HERE=$(cd "$(dirname "$0")" && pwd)
RELEASE=${IMAGE##*:}
VERIFY_BOOT=0
BOOTSTRAP_HASH=$(sha256sum "$HERE/startup.sh" | cut -d " " -f 1)
BOOT_ATTEMPT=$(openssl rand -hex 12)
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
  OLD_IMAGE=$(metadata_value prq-runner-image)
  OLD_SCRIPT=$(metadata_value startup-script)
  VERIFIED_BOOTSTRAP=$(metadata_value prq-runner-verified-bootstrap)
  echo "› Updating $NAME ($ZONE): runner image and startup script" >&2
  gcloud compute instances add-metadata "$NAME" --project "$PROJECT" --zone "$ZONE" \
    --metadata "prq-runner-image=$IMAGE,prq-runner-token=$TOKEN,prq-runner-boot-attempt=$BOOT_ATTEMPT" \
    --metadata-from-file "startup-script=$HERE/startup.sh" >/dev/null
  # Bring the kept VM to the wanted shape: machine type, Spot or standard, and at least the wanted disk (never shrunk).
  read -r CUR_MACHINE CUR_MODEL BOOT_DISK < <(python3 -c '
import json, sys
vm = json.load(sys.stdin)
disk, = (d for d in vm["disks"] if d.get("boot"))
print(vm["machineType"].rsplit("/", 1)[-1], vm.get("scheduling", {}).get("provisioningModel", "STANDARD"), disk["source"].rsplit("/", 1)[-1])
' <<<"$METADATA")
  CUR_DISK=$(gcloud compute disks describe "$BOOT_DISK" --project "$PROJECT" --zone "$ZONE" --format 'value(sizeGb)')
  RESHAPE=0
  if [ "$CUR_MACHINE" != "$MACHINE" ] || [ "$CUR_MODEL" != "$WANT_MODEL" ] || [ "$CUR_DISK" -lt "$DISK_GB" ]; then
    RESHAPE=1
    echo "› Changing $NAME from $CUR_MACHINE/$CUR_MODEL/${CUR_DISK} GB to $MACHINE/$WANT_MODEL/$(( CUR_DISK > DISK_GB ? CUR_DISK : DISK_GB )) GB" >&2
    [ "$(instance describe "$NAME" --format 'value(status)')" = TERMINATED ] || instance stop "$NAME" --quiet >/dev/null
    [ "$CUR_MACHINE" = "$MACHINE" ] || instance set-machine-type "$NAME" --machine-type "$MACHINE" >/dev/null
    if [ "$CUR_MODEL" != "$WANT_MODEL" ]; then
      if [ "$SPOT" = true ]; then
        instance set-scheduling "$NAME" --provisioning-model SPOT --instance-termination-action STOP \
          --maintenance-policy TERMINATE --no-restart-on-failure >/dev/null
      else
        # Spot instances may have preemptible=true in their current scheduling settings. Clear it in the same request.
        if ! scheduling_error=$(instance set-scheduling "$NAME" --provisioning-model STANDARD --no-preemptible \
          --clear-instance-termination-action --maintenance-policy MIGRATE --restart-on-failure 2>&1); then
          if [ "$CUR_MODEL" = SPOT ] && grep -Fq 'For preemptible, only allowed provisioning_model value is SPOT' <<<"$scheduling_error"; then
            echo "::warning::GCP rejected in-place conversion of $NAME to Standard. Keeping this VM on Spot and proceeding with the verified runner deployment." >&2
          else
            printf '%s\n' "$scheduling_error" >&2
            exit 1
          fi
        fi
      fi
    fi
    [ "$CUR_DISK" -ge "$DISK_GB" ] || gcloud compute disks resize "$BOOT_DISK" --project "$PROJECT" --zone "$ZONE" --size "${DISK_GB}GB" --quiet >/dev/null
  fi
  if [ "$RESHAPE" = 1 ] || [ "${PRQ_RUNNER_VERIFY_BOOT:-0}" = 1 ] || [ "$OLD_IMAGE" != "$IMAGE" ] || \
     [ "$OLD_SCRIPT" != "$(cat "$HERE/startup.sh")" ] || [ "$VERIFIED_BOOTSTRAP" != "$BOOTSTRAP_HASH" ]; then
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
  SCHED=(--provisioning-model STANDARD --maintenance-policy MIGRATE)
  [ "$SPOT" = true ] && SCHED=(--provisioning-model SPOT --instance-termination-action STOP)
  gcloud compute instances create "$NAME" --project "$PROJECT" --zone "$ZONE" \
    --machine-type "$MACHINE" "${SCHED[@]}" \
    --image-family debian-12 --image-project debian-cloud \
    --boot-disk-size "${DISK_GB}GB" --boot-disk-type pd-balanced --no-boot-disk-auto-delete \
    --network default --subnet default --private-network-ip "$ADDRESS" --network-tier STANDARD \
    --tags "$NAME" --labels prq-runner=managed \
    --service-account "$SA" --scopes cloud-platform \
    --metadata "prq-runner-image=$IMAGE,prq-runner-token=$TOKEN,prq-runner-boot-attempt=$BOOT_ATTEMPT" \
    --metadata-from-file "startup-script=$HERE/startup.sh" >/dev/null
  VERIFY_BOOT=1
fi

wait_for_boot() {
  echo "› Checking network isolation and the npm registry on $NAME for release $RELEASE" >&2
  local out marker="release=$RELEASE attempt=$BOOT_ATTEMPT"
  for _ in $(seq 1 48); do
    out=$(instance get-serial-port-output "$NAME" --port 1 2>/dev/null || true)
    if grep -Fq "prq-runner: ready $marker" <<<"$out"; then
      # Say in the deploy log whether agents may run their own commands on this VM.
      grep -oE "prq-runner: (agent-commands=[a-z]+|runner AppArmor profile not loaded[^[:cntrl:]]*)" <<<"$out" | sed 's/^/› /' | tail -2 >&2 || true
      return 0
    fi
    if grep -Fq "prq-runner: disk-full $marker" <<<"$out"; then return 2; fi
    if grep -Fq -e "prq-runner: isolation-failed $marker" -e "prq-runner: startup-failed $marker" <<<"$out"; then break; fi
    sleep 10
  done
  grep -F -e "prq-runner: isolation-failed $marker" -e "prq-runner: startup-failed $marker" <<<"$out" | tail -3 >&2 || true
  PROJECT="$PROJECT" REGION="$REGION" ZONE="$ZONE" bash "$HERE/inspect-boot.sh" >&2 || true
  return 1
}

grow_boot_disk() {
  local disk size next
  disk=$(instance describe "$NAME" --format=json | python3 -c '
import json, sys
instance = json.load(sys.stdin)
assert instance.get("labels", {}).get("prq-runner") == "managed", "Not a managed runner VM"
disk, = (item for item in instance["disks"] if item.get("boot"))
assert disk.get("autoDelete") is False, "Runner VM boot disk must be retained"
print(disk["source"].rsplit("/", 1)[-1])
')
  size=$(gcloud compute disks describe "$disk" --project "$PROJECT" --zone "$ZONE" --format 'value(sizeGb)')
  [[ "$size" =~ ^[0-9]+$ ]] || return 1
  next=$(( size + 10 > MAX_DISK_GB ? MAX_DISK_GB : size + 10 ))
  if [ "$next" -le "$size" ]; then
    echo "::error::Runner disk is still full after cache cleanup, and cannot expand beyond ${MAX_DISK_GB} GB." >&2
    return 1
  fi
  echo "› Expanding retained runner boot disk from $size GB to $next GB" >&2
  instance stop "$NAME" --quiet >/dev/null
  gcloud compute disks resize "$disk" --project "$PROJECT" --zone "$ZONE" --size "${next}GB" --quiet >/dev/null
  BOOT_ATTEMPT=$(openssl rand -hex 12)
  instance add-metadata "$NAME" --metadata "prq-runner-boot-attempt=$BOOT_ATTEMPT" >/dev/null
  instance start "$NAME" --quiet >/dev/null
}

if [ "$VERIFY_BOOT" = 1 ]; then
  while true; do
    status=0
    wait_for_boot || status=$?
    if [ "$status" = 0 ]; then break; fi
    if [ "$status" = 2 ]; then grow_boot_disk; continue; fi
    echo "::error::Runner VM did not verify Linux network isolation and npm registry access for release $RELEASE." >&2
    exit 1
  done
  instance add-metadata "$NAME" --metadata "prq-runner-verified-bootstrap=$BOOTSTRAP_HASH" >/dev/null
  echo "› Runner VM verified Linux network isolation and an npm tarball download for release $RELEASE" >&2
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
  echo "Runner__Vm__MaxDiskGb=$MAX_DISK_GB"
  echo "Runner__Vm__IdleMinutes=15"
  echo "Runner__Vm__MaxSessions=2"
} > "$OUT"
