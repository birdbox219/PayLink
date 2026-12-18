#!/usr/bin/env bash
# Exercise already-tested local images on a new, loopback-only project.
set -euo pipefail
umask 077
prefix=${1:-paylink}
[[ "$prefix" =~ ^[a-z0-9][a-z0-9_-]*$ ]]
scratch=$(mktemp -d)
project="paylink-rehearsal-$(openssl rand -hex 8)"
base=(docker compose -p "$project" --env-file "$scratch/.env.staging" --profile topupnet -f compose.yaml -f compose.staging.yaml)
cleanup() {
  "${base[@]}" down -v >/dev/null
  rm -rf -- "$scratch"
}
here=$PWD
(cd "$scratch" && bash "$here/scripts/local-secrets.sh" .env.staging)
trap cleanup EXIT
echo 'services:' > "$scratch/pins.yaml"
for service in db-migrator paylink-api paylink-web electroco-mock aquaco-mock topupnet-mock postgres rabbitmq gateway; do
  case "$service" in
    postgres) image=postgres:17-alpine ;;
    rabbitmq) image=rabbitmq:4-management-alpine ;;
    gateway) image=caddy:2.10-alpine ;;
    *) image="$prefix-$service" ;;
  esac
  id=$(docker image inspect --format '{{.Id}}' "$image")
  echo "$service $id"
  printf '  %s:\n    image: "%s"\n' "$service" "$id" >> "$scratch/pins.yaml"
  if [[ "$service" == paylink-web ]]; then web_id=$id; fi
done
stage=("${base[@]}" -f "$scratch/pins.yaml")
"${stage[@]}" up -d --no-build --pull never
ca="$scratch/root.crt"
for attempt in {1..30}; do
  if "${stage[@]}" cp gateway:/data/caddy/pki/authorities/local/root.crt "$ca" 2>/dev/null; then break; fi
  sleep 1
done
probe() {
  curl --noproxy '*' --max-time 4 -fs --cacert "$ca" "https://localhost:8443/$1"
}
ready() {
  for attempt in {1..45}; do
    if probe health/ready | grep -Fx Healthy && probe health/live | grep -Fx Healthy && probe index.html >/dev/null; then
      return 0
    fi
    sleep 2
  done
  return 1
}
ready
python3 tests/operations/security-scan.py --base https://localhost:8443 --ca "$ca"
export PYTHONUSERBASE="$(python3 -m site --user-base)"
export PLAYWRIGHT_BROWSERS_PATH="${PLAYWRIGHT_BROWSERS_PATH:-$HOME/.cache/ms-playwright}"
export NODE_EXTRA_CA_CERTS="$ca" WEB_TLS=1
export COMPOSE_PROJECT_NAME="$project" COMPOSE_ENV_FILES="$scratch/.env.staging"
export COMPOSE_FILE="compose.yaml:compose.staging.yaml:$scratch/pins.yaml"
mkdir -p "$scratch/browser/.pki/nssdb"
certutil -N -d "sql:$scratch/browser/.pki/nssdb" --empty-password
certutil -A -d "sql:$scratch/browser/.pki/nssdb" -n PayLinkTest -t C,, -i "$ca"
export FIXTURE_PASSWORD="Aa7!$(openssl rand -hex 24)"
HOME="$scratch/browser" bash tests/e2e/compose.sh
ledger() {
  "${stage[@]}" exec -T postgres psql -X -v ON_ERROR_STOP=1 -At -U postgres -d paylink <tests/operations/check.sql
}
ledger > "$scratch/before"
cat "$scratch/before"
# A deliberately incompatible web image should fail HTTPS smoke. Leave the database untouched.
printf 'services:\n  paylink-web:\n    image: "%s"\n    entrypoint: ["/bin/false"]\n' \
  "$(docker image inspect --format '{{.Id}}' caddy:2.10-alpine)" > "$scratch/bad.yaml"
"${stage[@]}" -f "$scratch/bad.yaml" up -d --no-deps --no-build --pull never paylink-web
if probe index.html >/dev/null; then echo 'Expected a failed web smoke'; exit 1; fi
start=$SECONDS
"${stage[@]}" up -d --no-deps --no-build --pull never paylink-web
ready
[[ "$(docker inspect -f '{{.Image}}' "$("${stage[@]}" ps -q paylink-web)")" == "$web_id" ]]
ledger > "$scratch/after"
diff -u "$scratch/before" "$scratch/after"
echo "Restored the verified web image and reconciled the ledger in $((SECONDS - start)) seconds."
# A broker outage must remain distinguishable from a database outage.
"${stage[@]}" stop rabbitmq
ready
python3 tests/operations/alerts.py "$ca"
"${stage[@]}" start rabbitmq
# A database outage must remove the instance from traffic without triggering a restart loop.
"${stage[@]}" stop postgres
probe health/live | grep -Fx Healthy
[[ $(curl --noproxy '*' --max-time 15 -sS --cacert "$ca" -o /dev/null -w '%{http_code}' https://localhost:8443/health/ready) == 503 ]]
"${stage[@]}" start postgres
ready
ledger > "$scratch/recovered"
diff -u "$scratch/before" "$scratch/recovered"
"${stage[@]}" logs --no-color 2>&1 | python3 tests/operations/check-logs.py "$scratch/.env.staging"
