#!/usr/bin/env bash
# One-time Google Cloud setup for the Spot runner VM (run by a project owner, e.g. in Cloud Shell). Safe to re-run.
# After this, every deploy creates/updates the VM itself (deploy/runner-vm/provision.sh, run by .github/workflows/deploy.yml).
#
#   bash deploy/runner-vm/setup-gcp.sh <project-id> [region]
#
# What it sets up:
# - service account prq-runner-vm: may only pull images from the "prq" Artifact Registry repository
# - firewall: the runner port (8080) is reachable only from the API VM (network tag prq-vm); nothing else comes in
# - a fixed private address for the runner, so its URL never changes
# - the API VM's account (prq-vm) may get, start and stop that VM (custom role, nothing more)
# - the deploy account (prq-deploy) may create/update instances and attach prq-runner-vm to them
# - GitHub variable RUNNER_VM_ENABLED=true (when the GitHub CLI is signed in), which turns the VM on in the deploy workflow
#
# Optional environment: PRQ_REPO (default vqviet03/pr-quality-api), PRQ_RUNNER_VM (default prq-runner-vm).
set -euo pipefail

PROJECT=${1:?usage: setup-gcp.sh <project-id> [region]}
REGION=${2:-us-west1}
NAME=${PRQ_RUNNER_VM:-prq-runner-vm}
REPO=${PRQ_REPO:-vqviet03/pr-quality-api}

gcloud config set project "$PROJECT" >/dev/null
gcloud services enable compute.googleapis.com artifactregistry.googleapis.com iam.googleapis.com >/dev/null

sa() {   # sa <name> <display name>
  gcloud iam service-accounts describe "$1@$PROJECT.iam.gserviceaccount.com" >/dev/null 2>&1 \
    || gcloud iam service-accounts create "$1" --display-name "$2" >/dev/null
  echo "$1@$PROJECT.iam.gserviceaccount.com"
}
RUNNER_VM_SA=$(sa prq-runner-vm "PR Quality runner VM (pulls the runner image only)")
VM_SA="prq-vm@$PROJECT.iam.gserviceaccount.com"
DEPLOY_SA="prq-deploy@$PROJECT.iam.gserviceaccount.com"
for a in "$VM_SA" "$DEPLOY_SA"; do
  gcloud iam service-accounts describe "$a" >/dev/null 2>&1 || { echo "Missing $a: run deploy/vm/gcp-create.sh first." >&2; exit 1; }
done

echo "› Runner VM may pull the runner image"
gcloud artifacts repositories add-iam-policy-binding prq --location "$REGION" \
  --member "serviceAccount:$RUNNER_VM_SA" --role roles/artifactregistry.reader >/dev/null

echo "› Firewall: runner port only from the API VM"
gcloud compute firewall-rules describe "$NAME-from-api" >/dev/null 2>&1 \
  || gcloud compute firewall-rules create "$NAME-from-api" --network default --direction INGRESS \
       --allow tcp:8080 --source-tags prq-vm --target-tags "$NAME" >/dev/null

echo "› Fixed private address"
gcloud compute addresses describe "$NAME-internal" --region "$REGION" >/dev/null 2>&1 \
  || gcloud compute addresses create "$NAME-internal" --region "$REGION" --subnet default >/dev/null
echo "  $(gcloud compute addresses describe "$NAME-internal" --region "$REGION" --format='value(address)')"

echo "› API VM may start and stop the runner VM"
ROLE=prqRunnerController
PERMS=compute.instances.get,compute.instances.start,compute.instances.stop,compute.instances.resume,compute.zoneOperations.get,compute.disks.get,compute.disks.resize
if gcloud iam roles describe "$ROLE" --project "$PROJECT" >/dev/null 2>&1; then
  gcloud iam roles update "$ROLE" --project "$PROJECT" --permissions "$PERMS" --quiet >/dev/null
else
  gcloud iam roles create "$ROLE" --project "$PROJECT" --title "PR Quality runner controller" --permissions "$PERMS" >/dev/null
fi
gcloud projects add-iam-policy-binding "$PROJECT" --member "serviceAccount:$VM_SA" \
  --role "projects/$PROJECT/roles/$ROLE" --condition None >/dev/null
# Starting a VM that carries a service account requires acting as that account (iam.serviceAccounts.actAs), on it only.
gcloud iam service-accounts add-iam-policy-binding "$RUNNER_VM_SA" \
  --member "serviceAccount:$VM_SA" --role roles/iam.serviceAccountUser >/dev/null

echo "› Deploy account may create and update the runner VM"
gcloud projects add-iam-policy-binding "$PROJECT" --member "serviceAccount:$DEPLOY_SA" \
  --role roles/compute.instanceAdmin.v1 --condition None >/dev/null
gcloud iam service-accounts add-iam-policy-binding "$RUNNER_VM_SA" \
  --member "serviceAccount:$DEPLOY_SA" --role roles/iam.serviceAccountUser >/dev/null

if command -v gh >/dev/null && gh auth status >/dev/null 2>&1; then
  gh variable set RUNNER_VM_ENABLED -R "$REPO" -b true
  echo "Done. The next deploy creates the runner VM."
else
  echo "Done. Set the GitHub variable RUNNER_VM_ENABLED=true on $REPO (Settings → Secrets and variables → Actions → Variables);"
  echo "the next deploy then creates the runner VM."
fi
