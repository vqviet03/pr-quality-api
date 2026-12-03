#!/usr/bin/env bash
# Read only. Keep raw serial output out of GitHub logs.
set -euo pipefail
: "${PROJECT:?}" "${REGION:?}"

NAME=${PRQ_RUNNER_VM:-prq-runner-vm}
ZONE=${ZONE:-$(gcloud compute instances list --project "$PROJECT" --filter 'name=prq' --format 'value(zone.basename())' | head -1)}
ZONE=${ZONE:-$REGION-b}

gcloud compute instances get-serial-port-output "$NAME" --project "$PROJECT" --zone "$ZONE" --port 1 \
  | sed -n 's/^.*Metadata key("startup-script"), command("\/bin\/bash"): //p' \
  | grep -Ei '^prq-runner: |^(docker: |Docker runner pull failed: |Error response from daemon: |Error saving credentials: |failed to register layer: |failed to copy: |curl: \(|denied: |unauthorized: )' \
  | sed -E 's#(https?://[^[:space:]?]+)\?[^[:space:]]+#\1#g; s/[[:cntrl:]]//g' | tail -30
