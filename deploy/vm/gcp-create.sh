#!/usr/bin/env bash
# Creates everything PR Quality needs on Google Cloud, sized for the free tier, and configures the GitHub repository.
#
#   e2-micro VM (API + Portal + worker + Caddy)  ──ID token──▶  Cloud Run service "prq-runner" (workspaces, Playwright)
#
# - VM: e2-micro, 30 GB standard disk, static IP, its own service account (only allowed to call the runner).
# - Runner: Cloud Run, scales to zero, no unauthenticated access, its own service account with no permissions.
# - GitHub Actions deploys with Workload Identity Federation (no Google key is stored in GitHub) and SSH to the VM.
#
# Run it in Cloud Shell (or anywhere gcloud is signed in). Safe to re-run: existing resources are kept.
#
#   bash gcp-create.sh <project-id> [zone]
#
# Optional environment: PRQ_REPO (default vqviet03/pr-quality-api), PRQ_VM_NAME (default prq),
# PRQ_MACHINE_TYPE (default e2-micro).
set -euo pipefail

PROJECT=${1:?usage: gcp-create.sh <project-id> [zone]}
ZONE=${2:-us-west1-b}   # Oregon: free-tier region, next to the Neon projects (aws-us-west-2)
REGION=${ZONE%-*}
NAME=${PRQ_VM_NAME:-prq}
MACHINE=${PRQ_MACHINE_TYPE:-e2-micro}
REPO=${PRQ_REPO:-vqviet03/pr-quality-api}
KEY_DIR="$HOME/.prq-deploy"
KEY="$KEY_DIR/id_ed25519"
KNOWN="$KEY_DIR/known_hosts"

case "$REGION" in
  us-west1|us-central1|us-east1) ;;
  *) echo "Note: the free e2-micro is only in us-west1, us-central1 and us-east1; $REGION will be billed." ;;
esac

gcloud config set project "$PROJECT" >/dev/null
NUMBER=$(gcloud projects describe "$PROJECT" --format='value(projectNumber)')
echo "› Enabling APIs (Compute, Cloud Run, Artifact Registry, IAM, Workload Identity)"
gcloud services enable compute.googleapis.com run.googleapis.com artifactregistry.googleapis.com \
  iam.googleapis.com iamcredentials.googleapis.com sts.googleapis.com

sa() {   # sa <name> <display name>
  gcloud iam service-accounts describe "$1@$PROJECT.iam.gserviceaccount.com" >/dev/null 2>&1 \
    || gcloud iam service-accounts create "$1" --display-name "$2"
  echo "$1@$PROJECT.iam.gserviceaccount.com"
}
echo "› Service accounts"
VM_SA=$(sa prq-vm "PR Quality VM (calls the runner)")
RUNNER_SA=$(sa prq-runner "PR Quality runner (no permissions)")
DEPLOY_SA=$(sa prq-deploy "PR Quality GitHub deploy")

echo "› Artifact Registry (runner image; keeps the 2 newest versions)"
gcloud artifacts repositories describe prq --location "$REGION" >/dev/null 2>&1 \
  || gcloud artifacts repositories create prq --repository-format docker --location "$REGION" --description "PR Quality images"
POLICY=$(mktemp)
cat > "$POLICY" <<'EOF'
[
  {"name": "keep-newest", "action": {"type": "Keep"}, "mostRecentVersions": {"keepCount": 2}},
  {"name": "delete-rest", "action": {"type": "Delete"}, "condition": {"tagState": "ANY"}}
]
EOF
gcloud artifacts repositories set-cleanup-policies prq --location "$REGION" --policy "$POLICY" --no-dry-run >/dev/null
rm -f "$POLICY"

echo "› Deploy permissions (Cloud Run, push runner image, run the runner as its service account)"
gcloud projects add-iam-policy-binding "$PROJECT" --member "serviceAccount:$DEPLOY_SA" --role roles/run.admin --condition None >/dev/null
gcloud artifacts repositories add-iam-policy-binding prq --location "$REGION" --member "serviceAccount:$DEPLOY_SA" --role roles/artifactregistry.writer >/dev/null
gcloud iam service-accounts add-iam-policy-binding "$RUNNER_SA" --member "serviceAccount:$DEPLOY_SA" --role roles/iam.serviceAccountUser >/dev/null

echo "› Workload Identity Federation for GitHub Actions ($REPO, branch main only)"
# Own pool and provider names, so a project that already trusts GitHub for another app is left as it is.
POOL=prq-github
gcloud iam workload-identity-pools describe "$POOL" --location global >/dev/null 2>&1 \
  || gcloud iam workload-identity-pools create "$POOL" --location global --display-name "PR Quality GitHub Actions"
gcloud iam workload-identity-pools providers describe github --location global --workload-identity-pool "$POOL" >/dev/null 2>&1 \
  || gcloud iam workload-identity-pools providers create-oidc github --location global --workload-identity-pool "$POOL" \
       --issuer-uri https://token.actions.githubusercontent.com \
       --attribute-mapping "google.subject=assertion.sub,attribute.repository=assertion.repository,attribute.ref=assertion.ref" \
       --attribute-condition "assertion.repository=='$REPO' && assertion.ref=='refs/heads/main'"
WIF_PROVIDER="projects/$NUMBER/locations/global/workloadIdentityPools/$POOL/providers/github"
gcloud iam service-accounts add-iam-policy-binding "$DEPLOY_SA" --role roles/iam.workloadIdentityUser \
  --member "principalSet://iam.googleapis.com/projects/$NUMBER/locations/global/workloadIdentityPools/$POOL/attribute.repository/$REPO" >/dev/null

mkdir -p "$KEY_DIR" && chmod 700 "$KEY_DIR"
[ -f "$KEY" ] || ssh-keygen -t ed25519 -N '' -C "$NAME-deploy" -f "$KEY" -q

echo "› Static IP"
gcloud compute addresses describe "$NAME-ip" --region "$REGION" >/dev/null 2>&1 \
  || gcloud compute addresses create "$NAME-ip" --region "$REGION" --network-tier STANDARD
IP=$(gcloud compute addresses describe "$NAME-ip" --region "$REGION" --format='value(address)')

echo "› Firewall (HTTP/HTTPS for users, SSH for the deploy workflow; SSH accepts keys only)"
gcloud compute firewall-rules describe "$NAME-allow-web" >/dev/null 2>&1 \
  || gcloud compute firewall-rules create "$NAME-allow-web" --allow tcp:80,tcp:443,udp:443 --target-tags "$NAME-vm"
gcloud compute firewall-rules describe "$NAME-allow-ssh" >/dev/null 2>&1 \
  || gcloud compute firewall-rules create "$NAME-allow-ssh" --allow tcp:22 --target-tags "$NAME-vm"

STARTUP=$(mktemp)
cat > "$STARTUP" <<'EOF'
#!/bin/bash
# First boot: Docker, a "deploy" user for the GitHub workflow, 2 GB swap (the VM has 1 GB of memory).
set -euo pipefail
[ -f /opt/prq/.ready ] && exit 0
export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install -y ca-certificates curl unattended-upgrades
command -v docker >/dev/null || curl -fsSL https://get.docker.com | sh
id deploy >/dev/null 2>&1 || useradd -m -s /bin/bash deploy
usermod -aG docker deploy
install -d -m 700 -o deploy -g deploy /home/deploy/.ssh
curl -fsS -H 'Metadata-Flavor: Google' \
  http://metadata.google.internal/computeMetadata/v1/instance/attributes/prq-deploy-key > /home/deploy/.ssh/authorized_keys
chown deploy:deploy /home/deploy/.ssh/authorized_keys && chmod 600 /home/deploy/.ssh/authorized_keys
if ! swapon --show | grep -q .; then
  fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
  echo '/swapfile none swap sw 0 0' >> /etc/fstab
  sysctl -w vm.swappiness=10 && echo 'vm.swappiness=10' > /etc/sysctl.d/90-prq.conf
fi
# Docker logs are capped per container in compose; keep the journal small too.
mkdir -p /etc/systemd/journald.conf.d && printf '[Journal]\nSystemMaxUse=200M\n' > /etc/systemd/journald.conf.d/prq.conf
systemctl restart systemd-journald
install -d -o deploy -g deploy /opt/prq /opt/prq/incoming /opt/prq/releases
touch /opt/prq/.ready
EOF

echo "› VM $NAME ($MACHINE, $ZONE)"
if ! gcloud compute instances describe "$NAME" --zone "$ZONE" >/dev/null 2>&1; then
  gcloud compute instances create "$NAME" \
    --zone "$ZONE" --machine-type "$MACHINE" \
    --image-family ubuntu-minimal-2404-lts-amd64 --image-project ubuntu-os-cloud \
    --boot-disk-size 30GB --boot-disk-type pd-standard \
    --address "$IP" --network-tier STANDARD --tags "$NAME-vm" \
    --service-account "$VM_SA" --scopes cloud-platform \
    --metadata-from-file startup-script="$STARTUP" \
    --metadata prq-deploy-key="$(cat "$KEY.pub")"
fi
rm -f "$STARTUP"

echo "› Waiting for first-boot setup (Docker install takes a few minutes)"
for _ in $(seq 1 60); do
  if ssh -i "$KEY" -o UserKnownHostsFile="$KNOWN" -o StrictHostKeyChecking=accept-new -o ConnectTimeout=5 -o BatchMode=yes \
       "deploy@$IP" 'test -f /opt/prq/.ready && docker compose version' >/dev/null 2>&1; then
    READY=1; break
  fi
  sleep 10
done
[ "${READY:-}" = 1 ] || { echo "VM did not become ready; check: gcloud compute instances get-serial-port-output $NAME --zone $ZONE" >&2; exit 1; }
# ssh-keygen -F also matches hashed entries (Cloud Shell hashes known_hosts), which a plain grep for the IP misses.
HOSTKEYS=$(ssh-keygen -F "$IP" -f "$KNOWN" | grep -v '^#' || true)
[ -n "$HOSTKEYS" ] || { echo "No host key for $IP in $KNOWN; remove the file and run this script again." >&2; exit 1; }

echo
echo "VM ready at $IP"
VARS=(GCP_PROJECT="$PROJECT" GCP_REGION="$REGION" GCP_WIF_PROVIDER="$WIF_PROVIDER" GCP_DEPLOY_SA="$DEPLOY_SA" GCP_RUNNER_SA="$RUNNER_SA" GCP_VM_SA="$VM_SA")
if ! command -v gh >/dev/null || ! gh auth status >/dev/null 2>&1; then
  echo "› GitHub CLI is not signed in: the values below are NOT set on $REPO yet (or run 'gh auth login' and this script again)."
fi
if command -v gh >/dev/null && gh auth status >/dev/null 2>&1; then
  echo "› Setting GitHub secrets and variables on $REPO"
  gh secret set VM_HOST -R "$REPO" -b "$IP"
  gh secret set VM_USER -R "$REPO" -b "deploy"
  gh secret set VM_SSH_KEY -R "$REPO" < "$KEY"
  gh secret set VM_KNOWN_HOSTS -R "$REPO" -b "$HOSTKEYS"
  for kv in "${VARS[@]}"; do gh variable set "${kv%%=*}" -R "$REPO" -b "${kv#*=}"; done
  echo "Done. Remaining: the PRQ_ENV_FILE secret and the DEPLOY_ENABLED variable (see docs/deploy-vm.md)."
else
  cat <<EOF
Add these in GitHub → $REPO → Settings → Secrets and variables → Actions.

── Secrets ──────────────────────────────────────────────
VM_HOST
$IP

VM_USER
deploy

VM_KNOWN_HOSTS
$HOSTKEYS

VM_SSH_KEY  (the whole private key, including the BEGIN/END lines)
$(cat "$KEY")

── Variables (tab "Variables", not secrets) ─────────────
EOF
  for kv in "${VARS[@]}"; do printf '%s\n%s\n\n' "${kv%%=*}" "${kv#*=}"; done
fi
echo
echo "DNS: create an A record for your domain pointing to $IP (or use $IP.sslip.io as PRQ_DOMAIN)."
