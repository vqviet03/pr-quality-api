#!/usr/bin/env bash
# Creates the PR Quality VM on Google Compute Engine and prints the GitHub secrets the deploy workflow needs.
# Run it in Cloud Shell (or anywhere gcloud is signed in). Safe to re-run: existing resources are kept.
#
#   bash gcp-create.sh <project-id> [zone]
#
# Optional environment: PRQ_VM_NAME (default prq), PRQ_MACHINE_TYPE (default e2-standard-2),
# PRQ_REPO (default vqviet03/pr-quality-api; used only when the GitHub CLI is signed in to set secrets).
set -euo pipefail

PROJECT=${1:?usage: gcp-create.sh <project-id> [zone]}
ZONE=${2:-us-west1-b}   # Oregon, next to the Neon projects (aws-us-west-2)
REGION=${ZONE%-*}
NAME=${PRQ_VM_NAME:-prq}
MACHINE=${PRQ_MACHINE_TYPE:-e2-standard-2}
REPO=${PRQ_REPO:-vqviet03/pr-quality-api}
KEY_DIR="$HOME/.prq-deploy"
KEY="$KEY_DIR/id_ed25519"
KNOWN="$KEY_DIR/known_hosts"

gcloud config set project "$PROJECT" >/dev/null
echo "› Enabling Compute Engine API"
gcloud services enable compute.googleapis.com

mkdir -p "$KEY_DIR" && chmod 700 "$KEY_DIR"
[ -f "$KEY" ] || ssh-keygen -t ed25519 -N '' -C "$NAME-deploy" -f "$KEY" -q

echo "› Static IP"
gcloud compute addresses describe "$NAME-ip" --region "$REGION" >/dev/null 2>&1 \
  || gcloud compute addresses create "$NAME-ip" --region "$REGION"
IP=$(gcloud compute addresses describe "$NAME-ip" --region "$REGION" --format='value(address)')

echo "› Firewall (HTTP/HTTPS for users, SSH for the deploy workflow; SSH accepts keys only)"
gcloud compute firewall-rules describe "$NAME-allow-web" >/dev/null 2>&1 \
  || gcloud compute firewall-rules create "$NAME-allow-web" --allow tcp:80,tcp:443,udp:443 --target-tags "$NAME-vm"
gcloud compute firewall-rules describe "$NAME-allow-ssh" >/dev/null 2>&1 \
  || gcloud compute firewall-rules create "$NAME-allow-ssh" --allow tcp:22 --target-tags "$NAME-vm"

STARTUP=$(mktemp)
cat > "$STARTUP" <<'EOF'
#!/bin/bash
# First boot: Docker, a "deploy" user for the GitHub workflow, swap for image builds.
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
  fallocate -l 4G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
  echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi
install -d -o deploy -g deploy /opt/prq /opt/prq/incoming /opt/prq/releases
touch /opt/prq/.ready
EOF

echo "› VM $NAME ($MACHINE, $ZONE)"
if ! gcloud compute instances describe "$NAME" --zone "$ZONE" >/dev/null 2>&1; then
  gcloud compute instances create "$NAME" \
    --zone "$ZONE" --machine-type "$MACHINE" \
    --image-family ubuntu-2404-lts-amd64 --image-project ubuntu-os-cloud \
    --boot-disk-size 40GB --boot-disk-type pd-balanced \
    --address "$IP" --tags "$NAME-vm" \
    --no-service-account --no-scopes \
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
HOSTKEYS=$(grep -h "$IP" "$KNOWN")

echo
echo "VM ready at $IP"
if command -v gh >/dev/null && gh auth status >/dev/null 2>&1; then
  echo "› Setting GitHub secrets on $REPO"
  gh secret set VM_HOST -R "$REPO" -b "$IP"
  gh secret set VM_USER -R "$REPO" -b "deploy"
  gh secret set VM_SSH_KEY -R "$REPO" < "$KEY"
  gh secret set VM_KNOWN_HOSTS -R "$REPO" -b "$HOSTKEYS"
  echo "Done. Remaining: PRQ_ENV_FILE secret and DEPLOY_ENABLED variable (see docs/deploy-vm.md)."
else
  cat <<EOF
Add these repository secrets in GitHub → $REPO → Settings → Secrets and variables → Actions:

VM_HOST
$IP

VM_USER
deploy

VM_KNOWN_HOSTS
$HOSTKEYS

VM_SSH_KEY  (the whole private key, including the BEGIN/END lines)
$(cat "$KEY")
EOF
fi
echo
echo "DNS: create an A record for your domain pointing to $IP (or use $IP.sslip.io as PRQ_DOMAIN)."
