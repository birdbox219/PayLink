#!/usr/bin/env bash
# Deploy the current Git commit of PayLink to a remote Docker host over SSH.
# Settings come from .paylink.env at the repository root; see .paylink.env.example.
#
# Usage: scripts/deploy.sh [--push] [--prune] [--no-verify] [--force]
set -euo pipefail

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
config="$repo_root/.paylink.env"

push=0
prune=0
verify=1
force=0
for arg in "$@"; do
  case "$arg" in
    --push) push=1 ;;
    --prune) prune=1 ;;
    --no-verify) verify=0 ;;
    --force) force=1 ;;
    -h|--help) sed -n '2,5p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Unknown option: $arg" >&2; exit 2 ;;
  esac
done

step() { printf '==> %s\n' "$*"; }
die() { printf 'error: %s\n' "$*" >&2; exit 1; }

[ -f "$config" ] || die "Missing $config. Copy .paylink.env.example to .paylink.env and set the host, key and Compose project."

set -a
# shellcheck disable=SC1090
. "$config"
set +a

host=${PAYLINK_SSH_HOST:-}
key=${PAYLINK_SSH_KEY:-}
project=${PAYLINK_COMPOSE_PROJECT:-paylink}
remote_port=${PAYLINK_REMOTE_PORT:-8080}

[ -n "$host" ] || die 'Set PAYLINK_SSH_HOST in .paylink.env.'
key=${key/#\~/$HOME}

opts=(-o BatchMode=yes -o ConnectTimeout=10 -o StrictHostKeyChecking=accept-new)
[ -n "$key" ] && opts+=(-i "$key")

bundle=""
cleanup() { [ -n "$bundle" ] && rm -f "$bundle"; }
trap cleanup EXIT

if [ "$push" = 1 ]; then
  step "Pushing $(git -C "$repo_root" rev-parse --short HEAD) to origin"
  git -C "$repo_root" push origin HEAD
fi

if [ -n "$(git -C "$repo_root" status --porcelain)" ]; then
  [ "$force" = 1 ] || {
    git -C "$repo_root" status --short
    die 'Commit or stash these changes first: a deployment sends committed files only. Use --force to deploy HEAD anyway.'
  }
  printf 'warning: uncommitted changes are present and will not be deployed\n' >&2
fi

rev=$(git -C "$repo_root" rev-parse --short HEAD)

step "Checking SSH access to $host"
ssh "${opts[@]}" "$host" 'echo reachable' >/dev/null 2>&1 ||
  die "Cannot reach $host over SSH. Start the Docker host and check PAYLINK_SSH_HOST/PAYLINK_SSH_KEY."

step "Packaging $rev"
bundle=$(mktemp "${TMPDIR:-/tmp}/paylink-$rev-XXXXXX.tar.gz")
git -C "$repo_root" archive --format=tar.gz -o "$bundle" HEAD

new_dir=$(ssh "${opts[@]}" "$host" "mktemp -d \$HOME/paylink-$rev.XXXXXX")
case "$new_dir" in
  /*) ;;
  *) die 'Could not create a release directory on the Docker host.' ;;
esac

step "Copying to $new_dir"
scp "${opts[@]}" "$bundle" "$host:$new_dir/source.tar.gz"

find_old=$(cat <<'EOF'
for d in $(ls -dt $HOME/paylink-*/ 2>/dev/null); do
  d=${d%/}
  if [ "$d" != "__NEW__" ] && [ -f "$d/.env" ] && [ -f "$d/compose.yaml" ]; then
    printf '%s' "$d"
    break
  fi
done
EOF
)
old_dir=$(ssh "${opts[@]}" "$host" "${find_old/__NEW__/$new_dir}")

if [ -n "$old_dir" ]; then
  step "Reusing .env from $old_dir"
else
  step 'No previous deployment found; generating .env on the host'
fi

prepare=$(cat <<'EOF'
set -eu
cd "__NEW__"
tar -xzf source.tar.gz
rm source.tar.gz
if [ -n "__OLD__" ] && [ -f "__OLD__/.env" ]; then
  cp "__OLD__/.env" .env
else
  bash scripts/local-secrets.sh .env
fi
chmod 600 .env
has_key() {
  grep -qE "^$1=" .env 2>/dev/null
}
ensure_var() {
  if ! has_key "$1"; then
    printf '%s=%s\n' "$1" "$2" >> .env
  fi
}
ensure_var PAYLINK_AUTH_ISSUER "paylink-local-$(openssl rand -hex 8)"
ensure_var PAYLINK_AUTH_AUDIENCE "paylink-local-client"
for key in POSTGRES_PASSWORD PAYLINK_API_PASSWORD RABBITMQ_PASSWORD PAYLINK_AUTH_SIGNING_KEY \
  TOPUPNET_SIGNING_SECRET ELECTROCO_V2_SIGNING_SECRET ELECTROCO_SETTLEMENT_SIGNING_KEY \
  AQUACO_SETTLEMENT_SIGNING_KEY TOPUPNET_SETTLEMENT_SIGNING_KEY NETCO_SETTLEMENT_SIGNING_KEY; do
  ensure_var "$key" "$(openssl rand -hex 32)"
done
ensure_var COMPOSE_PROFILES "topupnet"
ensure_var RABBITMQ_USER "paylink"
ensure_var ELECTROCO_API_VERSION "1"
ensure_var ELECTROCO_PAYMENT_DELAY_MS "0"
ensure_var AQUACO_PAYMENT_DELAY_MS "3000"
ensure_var TOPUPNET_CALLBACK_DELAY_MS "1500"
ensure_var TOPUPNET_DUPLICATE_CALLBACK "false"
ensure_var TOPUPNET_REFUSE "false"
ensure_var NETCO_CUTOFF "18:00"
docker compose -p __PROJECT__ --profile topupnet config --quiet
EOF
)
prepare=${prepare/__NEW__/$new_dir}
prepare=${prepare/__OLD__/$old_dir}
prepare=${prepare/__PROJECT__/$project}
ssh "${opts[@]}" "$host" "$prepare"

if ssh "${opts[@]}" "$host" 'docker info >/dev/null 2>&1'; then
  step "Building and starting project '$project'"
  ssh "${opts[@]}" "$host" "cd '$new_dir' && docker compose -p '$project' --profile topupnet up --build -d"
else
  step "Building and starting project '$project' (enter the sudo password if asked)"
  compose_command="cd '$new_dir' && sudo docker compose -p '$project' --profile topupnet up --build -d"
  if [ ! -t 0 ]; then
    printf 'warning: this shell cannot type the sudo password; the release is staged and ready.\n' >&2
    printf 'Run this in your own terminal:\n    ssh -t %s "%s"\n' "$host" "$compose_command" >&2
    exit 2
  fi
  ssh -t "${opts[@]}" "$host" "$compose_command"
fi

if [ "$verify" = 1 ]; then
  step 'Checking endpoints on the Docker host'
  checks=$(cat <<'EOF'
base=http://127.0.0.1:__PORT__
web=http://127.0.0.1:3000
for i in $(seq 1 30); do
  if curl -fsS --max-time 5 "$base/health" >/dev/null 2>&1; then break; fi
  sleep 2
done
status=0
check() {
  code=$(curl -s -o /tmp/paylink-probe -w '%{http_code}' --max-time 5 "$base$1" || echo 000)
  printf '    %-20s HTTP %s\n' "$1" "$code"
  [ "$code" = 200 ] || status=1
}
check /health/live
check /health/ready
check /api/system/info
check /openapi/v1.json
web_code=$(curl -s -o /tmp/paylink-probe -w '%{http_code}' --max-time 5 "$web/" || echo 000)
printf '    %-20s HTTP %s\n' "web-root" "$web_code"
[ "$web_code" = 200 ] || status=1
rm -f /tmp/paylink-probe
exit $status
EOF
)
  if ! ssh "${opts[@]}" "$host" "${checks/__PORT__/$remote_port}"; then
    printf 'warning: one or more endpoint checks failed; inspect: ssh %s "cd %s && docker compose -p %s logs --tail=100"\n' \
      "$host" "$new_dir" "$project" >&2
  fi
fi

if [ "$prune" = 1 ] && [ -n "$old_dir" ]; then
  step 'Removing previous release directories'
  prune_cmd=$(cat <<'EOF'
for d in $HOME/paylink-*; do
  [ -d "$d" ] || continue
  [ "$d" = "__NEW__" ] && continue
  case "${d##*/}" in
    paylink-[0-9a-f]*.[A-Za-z0-9]*) rm -rf "$d" ;;
  esac
done
EOF
)
  ssh "${opts[@]}" "$host" "${prune_cmd/__NEW__/$new_dir}" || printf 'warning: pruning old directories failed\n' >&2
fi

printf '\nDeployed %s to %s\n' "$rev" "$host"
printf '    project   %s\n' "$project"
printf '    directory %s\n' "$new_dir"
printf '    tunnel    ssh -N -L %s:127.0.0.1:%s %s\n' "$remote_port" "$remote_port" "$host"
