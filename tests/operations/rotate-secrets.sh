#!/usr/bin/env bash
# Rehearse JWT signing key and provider webhook secret rotation on an isolated disposable Compose project.
set -euo pipefail
umask 077

scratch=$(mktemp -d)
project="paylink-rotate-$(openssl rand -hex 6)"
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

old_jwt=$(grep '^PAYLINK_AUTH_SIGNING_KEY=' "$scratch/.env" | cut -d= -f2-)
new_jwt=$(openssl rand -hex 32)
old_topup=$(grep '^TOPUPNET_SIGNING_SECRET=' "$scratch/.env" | cut -d= -f2-)
new_topup=$(openssl rand -hex 32)
pw="Rot!$(openssl rand -hex 12)"

python3 - "$api_port" "$pw" "$scratch/token.txt" <<'PY'
import json, sys, urllib.request
base, pw, out = f"http://127.0.0.1:{sys.argv[1]}/api/", sys.argv[2], sys.argv[3]
def call(path, data=None, token="", key=None):
    h = {"Content-Type": "application/json"}
    if token: h["Authorization"] = "Bearer " + token
    if key: h["Idempotency-Key"] = key
    req = urllib.request.Request(base + path, json.dumps(data).encode() if data is not None else None, h)
    with urllib.request.urlopen(req, timeout=15) as r:
        return json.load(r)
call("auth/register", {"name": "Rotate User", "email": "rotate@example.org", "phone": "01077770001", "password": pw})
tok = call("auth/login", {"identifier": "rotate@example.org", "password": pw})["accessToken"]
call("wallets/topup/card", {"amount": "300.00", "currency": "EGP", "cardToken": "tok_visa_ok"}, tok, "rot-topup-1")
w = call("wallets/me", token=tok)
assert w["availableBalance"] == "300.00", w
with open(out, "w") as f:
    f.write(tok)
PY

echo "==> Rotating PAYLINK_AUTH_SIGNING_KEY"
python3 - "$scratch/.env" "PAYLINK_AUTH_SIGNING_KEY" "$new_jwt" <<'PY'
import sys
from pathlib import Path
p, k, v = Path(sys.argv[1]), sys.argv[2], sys.argv[3]
lines = [f"{k}={v}" if l.startswith(k + "=") else l for l in p.read_text().splitlines()]
p.write_text("\n".join(lines) + "\n")
PY

"${stack[@]}" up -d --no-deps --no-build --force-recreate paylink-api
ready

# Old JWT signed with the previous key must now fail with 401; fresh login must succeed.
python3 - "$api_port" "$pw" "$scratch/token.txt" <<'PY'
import json, sys, urllib.request, urllib.error
base, pw, old_tok = f"http://127.0.0.1:{sys.argv[1]}/api/", sys.argv[2], open(sys.argv[3]).read().strip()
try:
    urllib.request.urlopen(urllib.request.Request(base + "wallets/me", headers={"Authorization": "Bearer " + old_tok}), timeout=10)
    raise SystemExit("Old JWT was accepted after key rotation!")
except urllib.error.HTTPError as e:
    assert e.code == 401, f"Expected 401 for stale JWT, got {e.code}"
req = urllib.request.Request(base + "auth/login", json.dumps({"identifier": "rotate@example.org", "password": pw}).encode(), {"Content-Type": "application/json"})
with urllib.request.urlopen(req, timeout=10) as r:
    new_tok = json.load(r)["accessToken"]
with urllib.request.urlopen(urllib.request.Request(base + "wallets/me", headers={"Authorization": "Bearer " + new_tok}), timeout=10) as r:
    assert json.load(r)["availableBalance"] == "300.00"
open(sys.argv[3], "w").write(new_tok)
PY

echo "==> Rotating TOPUPNET_SIGNING_SECRET"
python3 - "$scratch/.env" "TOPUPNET_SIGNING_SECRET" "$new_topup" <<'PY'
import sys
from pathlib import Path
p, k, v = Path(sys.argv[1]), sys.argv[2], sys.argv[3]
lines = [f"{k}={v}" if l.startswith(k + "=") else l for l in p.read_text().splitlines()]
p.write_text("\n".join(lines) + "\n")
PY

"${stack[@]}" up -d --no-deps --no-build --force-recreate paylink-api topupnet-mock
ready

# Stale webhook signature must fail with 401; real TopUpNet payment using new secret must settle Completed.
python3 - "$api_port" "$old_topup" "$scratch/token.txt" <<'PY'
import hashlib, hmac, json, sys, time, urllib.error, urllib.request
base = f"http://127.0.0.1:{sys.argv[1]}/api/"
old_secret = sys.argv[2].encode()
tok = open(sys.argv[3]).read().strip()

body = json.dumps({"eventId": "EVT-OLD", "paymentReference": "PL-NONE", "externalReference": "TN-NONE", "principal": 50.00, "currency": "EGP", "outcome": "success"})
ts = str(int(time.time()))
sig = hmac.new(old_secret, f"{ts}.{body}".encode(), hashlib.sha256).hexdigest()
req = urllib.request.Request(base + "webhooks/topupnet", body.encode(), {
    "Content-Type": "application/json",
    "X-TopUpNet-Timestamp": ts,
    "X-TopUpNet-Signature": sig,
})
try:
    urllib.request.urlopen(req, timeout=10)
    raise SystemExit("Stale TopUpNet signature was accepted!")
except urllib.error.HTTPError as e:
    assert e.code in (401, 403), f"Expected 401/403 for stale webhook signature, got {e.code}"

def call(path, data=None, key=None):
    h = {"Content-Type": "application/json", "Authorization": "Bearer " + tok}
    if key: h["Idempotency-Key"] = key
    r = urllib.request.Request(base + path, json.dumps(data).encode() if data is not None else None, h)
    with urllib.request.urlopen(r, timeout=15) as resp:
        return json.load(resp)

q = call("bills/inquire", {"billerCode": "topupnet", "serviceCode": "mobile", "accountReference": "01012345678", "declaredPrincipal": "50.00"})
created = call("payments", {"quoteId": q["quoteId"], "authorizedTotal": q["total"], "currency": "EGP"}, "rot-pay-1")
ref = created["reference"]
for _ in range(30):
    st = call(f"payments/{ref}")["state"]
    if st == "Completed":
        break
    time.sleep(1)
else:
    raise SystemExit(f"Payment {ref} did not complete with rotated TopUpNet key (state={st})")
PY

"${stack[@]}" exec -T postgres psql -X -v ON_ERROR_STOP=1 -U postgres -d paylink < tests/operations/check.sql
echo "Secret rotation rehearsal passed (JWT signing key + TopUpNet webhook secret)."
