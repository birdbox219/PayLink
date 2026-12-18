#!/usr/bin/env bash
# Rehearse upgrading db-migrator, paylink-api, and paylink-web against an existing populated PostgreSQL volume.
set -euo pipefail
umask 077

scratch=$(mktemp -d)
project="paylink-upgrade-$(openssl rand -hex 6)"
base=(docker compose -p "$project" --env-file "$scratch/.env" --profile topupnet -f compose.yaml)

cleanup() {
  "${base[@]}" down -v >/dev/null 2>&1 || true
  rm -rf -- "$scratch"
}
trap cleanup EXIT

api_port=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')
web_port=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')

here=$PWD
(cd "$scratch" && bash "$here/scripts/local-secrets.sh" .env)
cat >> "$scratch/.env" <<EOF
COMPOSE_PROFILES=topupnet
RABBITMQ_USER=paylink
TOPUPNET_CALLBACK_DELAY_MS=200
TOPUPNET_DUPLICATE_CALLBACK=false
TOPUPNET_REFUSE=false
EOF

cat > "$scratch/ports.yaml" <<EOF
services:
  postgres:
    ports: !reset []
  rabbitmq:
    ports: !reset []
  electroco-mock:
    ports: !reset []
  aquaco-mock:
    ports: !reset []
  topupnet-mock:
    ports: !reset []
  paylink-api:
    ports: !override
      - "127.0.0.1:${api_port}:8080"
  paylink-web:
    ports: !override
      - "127.0.0.1:${web_port}:8080"
EOF

stack=("${base[@]}" -f "$scratch/ports.yaml")
"${stack[@]}" up -d --build

ready() {
  for _ in $(seq 1 45); do
    if curl -fsS --max-time 4 "http://127.0.0.1:${api_port}/health/ready" | grep -Fx Healthy >/dev/null; then
      return 0
    fi
    sleep 2
  done
  return 1
}
ready

pw="Upg!$(openssl rand -hex 12)"
python3 - "$api_port" "$pw" "$scratch/pre_state.json" <<'PY'
import json, sys, time, urllib.request
base, pw, out = f"http://127.0.0.1:{sys.argv[1]}/api/", sys.argv[2], sys.argv[3]
def call(path, data=None, token="", key=None):
    h = {"Content-Type": "application/json"}
    if token: h["Authorization"] = "Bearer " + token
    if key: h["Idempotency-Key"] = key
    req = urllib.request.Request(base + path, json.dumps(data).encode() if data is not None else None, h)
    with urllib.request.urlopen(req, timeout=15) as r:
        return json.load(r)

call("auth/register", {"name": "Upgrade Customer", "email": "upgrade@example.org", "phone": "01066660001", "password": pw})
tok = call("auth/login", {"identifier": "upgrade@example.org", "password": pw})["accessToken"]
call("wallets/topup/card", {"amount": "800.00", "currency": "EGP", "cardToken": "tok_visa_ok"}, tok, "upg-topup-1")

q_elec = call("bills/inquire", {"billerCode": "electroco", "serviceCode": "electricity", "accountReference": "METER-001"}, tok)
p_elec = call("payments", {"quoteId": q_elec["quoteId"], "authorizedTotal": q_elec["total"], "currency": "EGP"}, tok, "upg-elec-1")
for _ in range(30):
    st = call(f"payments/{p_elec['reference']}", token=tok)["state"]
    if st == "Completed":
        break
    time.sleep(1)
else:
    raise SystemExit("Pre-upgrade ElectroCo payment did not complete")

q_net = call("bills/inquire", {"billerCode": "netco", "serviceCode": "internet", "accountReference": "NET-UPG-1", "declaredPrincipal": "100.00"}, tok)
p_net = call("payments", {"quoteId": q_net["quoteId"], "authorizedTotal": q_net["total"], "currency": "EGP"}, tok, "upg-net-1")
w = call("wallets/me", token=tok)
json.dump({"available": w["availableBalance"], "held": w["heldBalance"], "elecRef": p_elec["reference"], "netRef": p_net["reference"]}, open(out, "w"))
PY

"${stack[@]}" exec -T postgres psql -X -v ON_ERROR_STOP=1 -U postgres -d paylink < tests/operations/check.sql > "$scratch/check-before"

echo "==> Upgrading db-migrator, paylink-api, and paylink-web against existing populated pgdata volume"
"${stack[@]}" up -d --build --no-deps --force-recreate db-migrator
# Wait for db-migrator one-shot completion
migrator_cid=$("${stack[@]}" ps -a -q db-migrator)
exit_code=$(docker wait "$migrator_cid")
[ "$exit_code" = "0" ] || { docker logs "$migrator_cid"; echo "db-migrator failed on populated DB: exit $exit_code"; exit 1; }

"${stack[@]}" up -d --no-deps --no-build --force-recreate paylink-api paylink-web
ready

python3 - "$api_port" "$pw" "$scratch/pre_state.json" <<'PY'
import json, sys, time, urllib.request
base, pw, pre = f"http://127.0.0.1:{sys.argv[1]}/api/", sys.argv[2], json.load(open(sys.argv[3]))
def call(path, data=None, token="", key=None):
    h = {"Content-Type": "application/json"}
    if token: h["Authorization"] = "Bearer " + token
    if key: h["Idempotency-Key"] = key
    req = urllib.request.Request(base + path, json.dumps(data).encode() if data is not None else None, h)
    with urllib.request.urlopen(req, timeout=15) as r:
        return json.load(r)

tok = call("auth/login", {"identifier": "upgrade@example.org", "password": pw})["accessToken"]
w = call("wallets/me", token=tok)
assert w["availableBalance"] == pre["available"], (w, pre)
assert w["heldBalance"] == pre["held"], (w, pre)
assert call(f"payments/{pre['elecRef']}", token=tok)["state"] == "Completed"
assert call(f"payments/{pre['netRef']}", token=tok)["state"] in ("FundsHeld", "SentToBiller")

# Execute a new TopUpNet payment post-upgrade to prove full pipeline continuity.
q = call("bills/inquire", {"billerCode": "topupnet", "serviceCode": "mobile", "accountReference": "01012345678", "declaredPrincipal": "50.00"}, tok)
p = call("payments", {"quoteId": q["quoteId"], "authorizedTotal": q["total"], "currency": "EGP"}, tok, "upg-post-1")
for _ in range(30):
    st = call(f"payments/{p['reference']}", token=tok)["state"]
    if st == "Completed":
        break
    time.sleep(1)
else:
    raise SystemExit("Post-upgrade payment did not complete")
PY

"${stack[@]}" exec -T postgres psql -X -v ON_ERROR_STOP=1 -U postgres -d paylink < tests/operations/check.sql
echo "Populated database upgrade rehearsal passed cleanly."
